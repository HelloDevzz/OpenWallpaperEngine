namespace OpenWallpaperEngine.Core.Rendering;

/// <summary>
/// Implements the <see cref="IWallpaperRenderer"/> lifecycle (state checks, serialization, cancellation,
/// failure tracking and disposal) so concrete renderers only implement the <c>On…Async</c> hooks.
/// </summary>
/// <remarks>
/// Awaits here deliberately keep the caller's synchronization context (no <c>ConfigureAwait(false)</c>):
/// hooks of UI-bound renderers such as WebView2 then run on the UI thread they were called from.
/// Hooks must honour their token; disposal waits for a running hook to return.
/// </remarks>
public abstract class WallpaperRendererBase : IWallpaperRenderer
{
    private static readonly RendererState[] FromCreated = [RendererState.Created];
    private static readonly RendererState[] FromReady = [RendererState.Ready];
    private static readonly RendererState[] FromRunning = [RendererState.Running];
    private static readonly RendererState[] FromPaused = [RendererState.Paused];
    private static readonly RendererState[] Resizable = [RendererState.Ready, RendererState.Running, RendererState.Paused];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly TaskCompletionSource _disposeCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _state = (int)RendererState.Created;
    private int _disposeStarted;

    /// <summary>Creates a renderer for <paramref name="context"/>.</summary>
    protected WallpaperRendererBase(RendererContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Context = context;
    }

    /// <inheritdoc />
    public RendererContext Context { get; }

    /// <inheritdoc />
    public RendererState State => (RendererState)Volatile.Read(ref _state);

    /// <inheritdoc />
    public Exception? LastError { get; private set; }

    /// <inheritdoc />
    public event EventHandler<RendererStateChangedEventArgs>? StateChanged;

    private bool IsDisposeStarted => Volatile.Read(ref _disposeStarted) != 0;

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        RunAsync(nameof(InitializeAsync), FromCreated, RendererState.Initializing, RendererState.Ready, null,
            OnInitializeAsync, cancellationToken);

    /// <inheritdoc />
    public Task LoadAsync(CancellationToken cancellationToken = default) =>
        RunAsync(nameof(LoadAsync), FromReady, RendererState.Loading, RendererState.Running, null,
            OnLoadAsync, cancellationToken);

    /// <inheritdoc />
    public Task PauseAsync(CancellationToken cancellationToken = default) =>
        RunAsync(nameof(PauseAsync), FromRunning, null, RendererState.Paused, RendererState.Paused,
            OnPauseAsync, cancellationToken);

    /// <inheritdoc />
    public Task ResumeAsync(CancellationToken cancellationToken = default) =>
        RunAsync(nameof(ResumeAsync), FromPaused, null, RendererState.Running, RendererState.Running,
            OnResumeAsync, cancellationToken);

    /// <inheritdoc />
    public Task ResizeAsync(RenderSize size, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size.Width, nameof(size));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size.Height, nameof(size));
        if (!double.IsFinite(size.DpiScale) || size.DpiScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(size), "DPI scale must be positive and finite.");

        return RunAsync(nameof(ResizeAsync), Resizable, null, null, null,
            token => OnResizeAsync(size, token), cancellationToken);
    }

    /// <summary>
    /// Cancels any running operation, waits for it to return, calls <see cref="OnDisposeAsync"/> once and
    /// moves to <see cref="RendererState.Disposed"/>. Safe to call more than once and concurrently. Errors
    /// from <see cref="OnDisposeAsync"/> are recorded in <see cref="LastError"/>, not thrown.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            await _disposeCompleted.Task;
            return;
        }

        GC.SuppressFinalize(this);
        try
        {
            _disposeCts.Cancel();
            await _gate.WaitAsync();

            Exception? disposeError = null;
            try
            {
                // Called in every state, including Failed, so partially allocated resources are released.
                await OnDisposeAsync();
            }
            catch (Exception ex)
            {
                disposeError = ex;
            }

            SetState(RendererState.Disposed, disposeError);
        }
        finally
        {
            // Late callers then fail with ObjectDisposedException from these objects as well.
            _disposeCts.Dispose();
            _gate.Dispose();
            _disposeCompleted.TrySetResult();
        }
    }

    /// <summary>
    /// Reports a failure detected outside a lifecycle call, such as a crashed render process. Waits for any
    /// running call to finish, then moves Ready, Running or Paused to <see cref="RendererState.Failed"/>.
    /// Does nothing in other states or once disposal has started, and never throws.
    /// </summary>
    /// <remarks>
    /// Do not await this from inside a hook: the hook holds the lifecycle gate this method waits for. A
    /// renderer that must abort a running hook should signal the hook directly and call this without waiting.
    /// </remarks>
    protected async Task ReportFailureAsync(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        try
        {
            if (IsDisposeStarted)
                return;
            await _gate.WaitAsync(_disposeCts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return; // Disposal started; the renderer goes to Disposed instead.
        }

        try
        {
            if (!IsDisposeStarted && State is RendererState.Ready or RendererState.Running or RendererState.Paused)
                SetState(RendererState.Failed, error);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Allocates resources. A throw or cancellation moves the renderer to Failed.</summary>
    protected abstract Task OnInitializeAsync(CancellationToken cancellationToken);

    /// <summary>Loads <see cref="RendererContext.EntryPath"/> and starts playback.</summary>
    protected abstract Task OnLoadAsync(CancellationToken cancellationToken);

    /// <summary>Pauses playback. Default: nothing.</summary>
    protected virtual Task OnPauseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Resumes playback. Default: nothing.</summary>
    protected virtual Task OnResumeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Applies a validated new size. Default: nothing.</summary>
    protected virtual Task OnResizeAsync(RenderSize size, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Releases everything the renderer allocated. Called exactly once, in any prior state.</summary>
    protected virtual ValueTask OnDisposeAsync() => ValueTask.CompletedTask;

    private async Task RunAsync(
        string operation,
        RendererState[] allowedFrom,
        RendererState? transient,
        RendererState? target,
        RendererState? noOpIn,
        Func<CancellationToken, Task> hook,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(IsDisposeStarted, this);
        cancellationToken.ThrowIfCancellationRequested();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        try
        {
            await _gate.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Only disposal can cancel the linked token otherwise.
            throw new ObjectDisposedException(GetType().FullName);
        }

        try
        {
            ObjectDisposedException.ThrowIf(IsDisposeStarted, this);
            var from = State;
            if (from == noOpIn)
                return;
            if (Array.IndexOf(allowedFrom, from) < 0)
                throw new InvalidOperationException($"{operation} is not allowed while the renderer is {from}.");

            if (transient is { } running)
                SetState(running);

            try
            {
                await hook(linked.Token);
            }
            catch (Exception ex) when (!IsDisposeStarted)
            {
                // When disposal interrupted the hook, the renderer goes straight to Disposed instead.
                SetState(RendererState.Failed, ex);
                throw;
            }

            if (target is { } next)
                SetState(next);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void SetState(RendererState next, Exception? error = null)
    {
        var previous = (RendererState)Interlocked.Exchange(ref _state, (int)next);
        if (error is not null)
            LastError = error;

        try
        {
            StateChanged?.Invoke(this, new RendererStateChangedEventArgs(previous, next, error));
        }
        catch (Exception)
        {
            // A faulty diagnostics handler must not corrupt the lifecycle.
        }
    }
}
