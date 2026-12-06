using System.Diagnostics;
using OpenWallpaperEngine.Core.Rendering;
using OpenWallpaperEngine.WallpaperHost.Web;

namespace OpenWallpaperEngine.WallpaperHost.Hosting;

/// <summary>Application shutdown phases, in order. <see cref="ForcedExit"/> is entered only by the user.</summary>
public enum ShutdownState
{
    /// <summary>Normal operation; renderers may be registered.</summary>
    Running,
    /// <summary>New renderers are refused.</summary>
    Draining,
    /// <summary>Waiting for every registered renderer to finish disposing.</summary>
    DisposingRenderers,
    /// <summary>Releasing per-profile resources. Nothing to release until profile coordinators exist (M3.2).</summary>
    ReleasingProfiles,
    /// <summary>Waiting until no WebView2 environment or controller is being created or left open.</summary>
    AwaitingCreations,
    /// <summary>Waiting (bounded) for the WebView2 browser process to exit.</summary>
    AwaitingBrowserExit,
    /// <summary>The UI thread may stop.</summary>
    ReadyToExit,
    /// <summary>The user chose to exit with work still pending. Not a safe shutdown.</summary>
    ForcedExit
}

/// <summary>Snapshot of shutdown progress.</summary>
/// <param name="State">Current phase.</param>
/// <param name="PendingCreations">WebView2 objects still being created or not yet closed.</param>
/// <param name="RenderersRemaining">Registered renderers not yet disposed.</param>
/// <param name="BrowserProcessExited">True once the browser process exited (or never started); false while unknown or after a timeout.</param>
/// <param name="Elapsed">Time since shutdown started.</param>
public sealed record ShutdownReport(
    ShutdownState State,
    int PendingCreations,
    int RenderersRemaining,
    bool BrowserProcessExited,
    TimeSpan Elapsed)
{
    /// <summary>True only when every renderer is disposed and nothing WebView2 is pending.</summary>
    public bool IsClean => State == ShutdownState.ReadyToExit && PendingCreations == 0 && RenderersRemaining == 0;
}

/// <summary>Timing for <see cref="ShutdownCoordinator"/>.</summary>
public sealed record ShutdownOptions
{
    /// <summary>After this long in a waiting phase, <see cref="ShutdownCoordinator.Warning"/> is raised. Never ends a wait.</summary>
    public TimeSpan WarningDelay { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long to wait for the browser process once nothing WebView2 is pending.</summary>
    public TimeSpan BrowserExitTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Orders application shutdown so the UI thread is never stopped while WebView2 work still needs it. The only
/// condition for <see cref="ShutdownState.ReadyToExit"/> is: every renderer disposed and
/// <see cref="WebViewEnvironmentProvider.PendingCreations"/> zero. Timeouts only raise warnings, except the
/// final browser-exit wait, which no longer needs the UI thread.
/// </summary>
/// <remarks>Use from the UI thread; await <see cref="ShutdownAsync"/> without blocking it.</remarks>
public sealed class ShutdownCoordinator
{
    private readonly WebViewEnvironmentProvider _provider;
    private readonly ShutdownOptions _options;
    private readonly HashSet<IWallpaperRenderer> _renderers = [];
    private readonly Lock _sync = new();
    private readonly Stopwatch _elapsed = new();
    private ShutdownState _state = ShutdownState.Running;
    private bool _browserExited;
    private Task<ShutdownReport>? _shutdown;

    /// <summary>Creates a coordinator for the renderers of <paramref name="provider"/>.</summary>
    public ShutdownCoordinator(WebViewEnvironmentProvider provider, ShutdownOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
        _options = options ?? new ShutdownOptions();
    }

    /// <summary>Raised on every phase change.</summary>
    public event EventHandler<ShutdownReport>? StateChanged;

    /// <summary>Raised when a waiting phase exceeds <see cref="ShutdownOptions.WarningDelay"/>. Shutdown keeps waiting.</summary>
    public event EventHandler<ShutdownReport>? Warning;

    /// <summary>Current phase.</summary>
    public ShutdownState State
    {
        get { lock (_sync) return _state; }
    }

    /// <summary>Tracks a renderer. False once shutdown has started: the caller must not start that renderer.</summary>
    public bool TryRegister(IWallpaperRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        lock (_sync)
        {
            if (_state != ShutdownState.Running)
                return false;
            _renderers.Add(renderer);
            return true;
        }
    }

    /// <summary>Stops tracking a renderer the host has disposed itself.</summary>
    public void Unregister(IWallpaperRenderer renderer)
    {
        lock (_sync)
            _renderers.Remove(renderer);
    }

    /// <summary>Current progress.</summary>
    public ShutdownReport GetReport()
    {
        lock (_sync)
        {
            var remaining = _renderers.Count(r => r.State != RendererState.Disposed);
            return new ShutdownReport(_state, _provider.PendingCreations, remaining, _browserExited, _elapsed.Elapsed);
        }
    }

    /// <summary>
    /// Runs shutdown to <see cref="ShutdownState.ReadyToExit"/>. Safe to call more than once; later calls
    /// return the same task. Stop the UI thread only when the returned report is clean.
    /// </summary>
    public Task<ShutdownReport> ShutdownAsync()
    {
        lock (_sync)
            return _shutdown ??= RunAsync();
    }

    /// <summary>
    /// Records that the user chose to exit now. Does not exit the process and does not make the shutdown safe;
    /// the report says how much WebView2 work was abandoned.
    /// </summary>
    public ShutdownReport ForceExit()
    {
        lock (_sync)
        {
            if (_state != ShutdownState.ReadyToExit)
                _state = ShutdownState.ForcedExit;
        }

        var report = GetReport();
        StateChanged?.Invoke(this, report);
        return report;
    }

    private async Task<ShutdownReport> RunAsync()
    {
        _elapsed.Start();
        SetState(ShutdownState.Draining);

        IWallpaperRenderer[] renderers;
        lock (_sync)
            renderers = [.. _renderers];

        SetState(ShutdownState.DisposingRenderers);
        // DisposeAsync never throws for WallpaperRendererBase; errors land in LastError.
        await WaitWithWarning(Task.WhenAll(renderers.Select(r => r.DisposeAsync().AsTask())));

        SetState(ShutdownState.ReleasingProfiles);

        SetState(ShutdownState.AwaitingCreations);
        await WaitWithWarning(_provider.WaitForNoPendingCreationsAsync());

        SetState(ShutdownState.AwaitingBrowserExit);
        var exited = await _provider.WaitForBrowserExitAsync(_options.BrowserExitTimeout);
        lock (_sync)
            _browserExited = exited;

        SetState(ShutdownState.ReadyToExit);
        _elapsed.Stop();
        return GetReport();
    }

    private async Task WaitWithWarning(Task wait)
    {
        using var cancel = new CancellationTokenSource();
        var delay = Task.Delay(_options.WarningDelay, cancel.Token);
        if (await Task.WhenAny(wait, delay) == delay)
            Warning?.Invoke(this, GetReport());
        await cancel.CancelAsync();
        await wait;
    }

    private void SetState(ShutdownState next)
    {
        lock (_sync)
        {
            if (_state == ShutdownState.ForcedExit)
                return;
            _state = next;
        }

        StateChanged?.Invoke(this, GetReport());
    }
}
