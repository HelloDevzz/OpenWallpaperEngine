using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.Web.WebView2.Core;
using OpenWallpaperEngine.Core.Rendering;
using OpenWallpaperEngine.Platform.Windows.Windowing;

namespace OpenWallpaperEngine.WallpaperHost.Web;

/// <summary>
/// Renders an HTML/CSS/JavaScript wallpaper with a WebView2 controller placed in a host-owned window.
/// Package files are served by an in-process handler; the page never sees <c>file://</c> URLs.
/// </summary>
/// <remarks>
/// <para>Lifecycle calls may come from any thread: every hook switches to <see cref="WebViewSurface.UiContext"/>
/// before touching WebView2. The host must not block that thread waiting for a call, or the call deadlocks.</para>
/// <para>Initialize always waits for controller creation to finish, because the SDK cannot cancel it; a cancel
/// or dispose during creation closes the controller as soon as it exists.</para>
/// <para><see cref="RendererOptions.MaxFrameRate"/> is not supported: WebView2 has no frame-rate cap.</para>
/// </remarks>
public sealed class WebRenderer : WallpaperRendererBase
{
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StreamCloseTimeout = TimeSpan.FromSeconds(2);

    private readonly WebViewSurface _surface;
    private readonly WebViewEnvironmentProvider _provider;
    private readonly string _hostName;
    private readonly string _packageFolder;
    private readonly Uri _entryUri;
    private readonly TaskCompletionSource<Exception> _crashed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CoreWebView2Controller? _controller;
    private CoreWebView2? _core;
    private WebResourceServer? _server;
    private TaskCompletionSource? _load;
    private ulong? _loadNavigationId;
    private int _uiThreadId;
    private int _blockedDownloads;
    private int _deniedPermissions;
    private int _blockedScreenCaptures;
    private int _blockedExternalLaunches;
    private int _suppressedDialogs;

    /// <summary>Creates a renderer for <paramref name="context"/> inside <paramref name="surface"/>.</summary>
    /// <exception cref="ArgumentException">The wallpaper has no id or folder, or the entry is outside the folder.</exception>
    public WebRenderer(RendererContext context, WebViewSurface surface, WebViewEnvironmentProvider provider)
        : base(context)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(surface.UiContext, nameof(surface));
        ArgumentNullException.ThrowIfNull(provider);
        if (string.IsNullOrWhiteSpace(context.Wallpaper.FolderPath))
            throw new ArgumentException("The wallpaper has no package folder.", nameof(context));

        _surface = surface;
        _provider = provider;
        _hostName = WebContentPolicy.GetHostName(context.Wallpaper.Id);
        _packageFolder = Path.GetFullPath(context.Wallpaper.FolderPath);
        _entryUri = WebContentPolicy.GetEntryUri(_hostName, _packageFolder, context.EntryPath);
    }

    /// <summary>The page's origin, e.g. <c>https://w-….invalid/</c>.</summary>
    public Uri Origin => new($"https://{_hostName}/");

    internal CoreWebView2? CoreWebView => _core;

    internal WebResourceServer? Server => _server;

    internal CoreWebView2Controller? Controller => _controller;

    /// <summary>Counts of blocked page actions, as evidence for tests that the handlers ran.</summary>
    internal (int Downloads, int Permissions, int ScreenCaptures, int ExternalLaunches, int Dialogs) Blocked =>
        (Volatile.Read(ref _blockedDownloads), Volatile.Read(ref _deniedPermissions),
            Volatile.Read(ref _blockedScreenCaptures), Volatile.Read(ref _blockedExternalLaunches),
            Volatile.Read(ref _suppressedDialogs));

    /// <inheritdoc />
    protected override async Task OnInitializeAsync(CancellationToken cancellationToken)
    {
        await SwitchToUi();
        _uiThreadId = Environment.CurrentManagedThreadId;
        EnsureSurface();

        var controller = await _provider.CreateControllerAsync(_surface.Handle);
        _controller = controller;
        if (cancellationToken.IsCancellationRequested)
        {
            CloseController();
            cancellationToken.ThrowIfCancellationRequested();
        }

        var environment = await _provider.GetEnvironmentAsync();
        var core = controller.CoreWebView2;
        _core = core;

        var settings = core.Settings;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false; // Ctrl+P print, Ctrl+S save, F5, F12…
        settings.AreDefaultScriptDialogsEnabled = false; // alert/confirm/prompt raise ScriptDialogOpening instead.
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;

        core.NavigationStarting += OnNavigationStarting;
        core.FrameNavigationStarting += OnFrameNavigationStarting;
        core.NavigationCompleted += OnNavigationCompleted;
        core.NewWindowRequested += OnNewWindowRequested;
        core.DownloadStarting += OnDownloadStarting;
        core.PermissionRequested += OnPermissionRequested;
        core.ScreenCaptureStarting += OnScreenCaptureStarting;
        core.LaunchingExternalUriScheme += OnLaunchingExternalUriScheme;
        core.ScriptDialogOpening += OnScriptDialogOpening;
        core.ProcessFailed += OnProcessFailed;

        _server = new WebResourceServer(environment, _hostName, _packageFolder, _provider.Limits,
            _provider.GlobalBudget, _surface.UiContext);
        _server.Attach(core);

        controller.AllowExternalDrop = false; // A dropped file would hand its contents to the page.
        controller.DefaultBackgroundColor = Color.Black;
        controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
        controller.ShouldDetectMonitorScaleChanges = false;
        ApplySize(Context.Monitor.Size);
        controller.IsVisible = false; // Shown only after the page loads, so no blank flash.
    }

    /// <inheritdoc />
    protected override async Task OnLoadAsync(CancellationToken cancellationToken)
    {
        await SwitchToUi();
        var (controller, core) = EnsureReady();

        var load = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _load = load;
        _loadNavigationId = null;
        try
        {
            using var registration = cancellationToken.Register(() => _surface.UiContext.Post(_ =>
            {
                if (load.TrySetCanceled(cancellationToken))
                    TryStop();
            }, null));
            core.Navigate(_entryUri.AbsoluteUri);
            await load.Task;
        }
        finally
        {
            _load = null;
            _loadNavigationId = null;
        }

        controller.IsVisible = true;
        core.IsMuted = Context.Options.Muted;
    }

    /// <inheritdoc />
    protected override async Task OnPauseAsync(CancellationToken cancellationToken)
    {
        await SwitchToUi();
        var (controller, core) = EnsureReady();
        core.IsMuted = true;
        // The SDK requires an invisible controller for TrySuspendAsync; it is best effort.
        controller.IsVisible = false;
        await AwaitOrCrash(core.TrySuspendAsync(), cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task OnResumeAsync(CancellationToken cancellationToken)
    {
        await SwitchToUi();
        var (controller, core) = EnsureReady();
        controller.IsVisible = true;
        core.Resume();
        core.IsMuted = Context.Options.Muted;
    }

    /// <inheritdoc />
    protected override async Task OnResizeAsync(RenderSize size, CancellationToken cancellationToken)
    {
        await SwitchToUi();
        EnsureReady();
        ApplySize(size);
    }

    /// <summary>
    /// Drains pending requests (each gets 503), closes the controller, then closes response streams once no read
    /// is running. Never destroys the host window.
    /// </summary>
    protected override async ValueTask OnDisposeAsync()
    {
        if (_controller is null && _server is null)
            return; // Never initialized: nothing on the UI thread to release.

        await SwitchToUi();
        Exception? error = null;
        var server = _server;

        if (server is not null)
        {
            try
            {
                await server.DrainAsync(DrainTimeout);
            }
            catch (Exception ex)
            {
                error ??= ex;
            }
        }

        if (_core is { } core)
        {
            try
            {
                Unsubscribe(core);
                server?.Detach(core);
            }
            catch (Exception ex)
            {
                error ??= ex; // Expected when the host window was already destroyed.
            }
        }

        try
        {
            CloseController();
        }
        catch (Exception ex)
        {
            error ??= ex;
        }

        if (server is not null)
        {
            server.CloseStreams();
            if (!await server.WaitForStreamsClosedAsync(StreamCloseTimeout))
            {
                error ??= new WebRendererException(
                    "Some response streams were still being read; each closes when its current read returns.");
            }
        }

        if (error is not null)
            ExceptionDispatchInfo.Throw(error);
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!WebContentPolicy.IsPackageUri(e.Uri, _hostName))
        {
            e.Cancel = true;
            return;
        }

        // While loading, follow the latest allowed top-level navigation (the page may redirect within its origin).
        if (_load is not null)
            _loadNavigationId = e.NavigationId;
    }

    private void OnFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        // about:blank and about:srcdoc frames load nothing and inherit the page's origin.
        if (e.Uri is not ("about:blank" or "about:srcdoc") && !WebContentPolicy.IsPackageUri(e.Uri, _hostName))
            e.Cancel = true;
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_load is not { } load || e.NavigationId != _loadNavigationId)
            return;

        if (e.IsSuccess && e.HttpStatusCode is 0 or (>= 200 and < 400))
        {
            load.TrySetResult();
            return;
        }

        load.TrySetException(new WebRendererException(
            $"The wallpaper page did not load (status {e.WebErrorStatus}, HTTP {e.HttpStatusCode})."));
    }

    private static void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e) => e.Handled = true;

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        e.Cancel = true;
        e.Handled = true;
        Interlocked.Increment(ref _blockedDownloads);
    }

    private void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        e.State = CoreWebView2PermissionState.Deny;
        e.Handled = true;
        Interlocked.Increment(ref _deniedPermissions);
    }

    private void OnScreenCaptureStarting(object? sender, CoreWebView2ScreenCaptureStartingEventArgs e)
    {
        e.Cancel = true; // The page gets NotAllowedError and no capture UI is shown.
        e.Handled = true;
        Interlocked.Increment(ref _blockedScreenCaptures);
    }

    private void OnLaunchingExternalUriScheme(object? sender, CoreWebView2LaunchingExternalUriSchemeEventArgs e)
    {
        e.Cancel = true;
        Interlocked.Increment(ref _blockedExternalLaunches);
    }

    // No Accept(): alert returns, confirm returns false, prompt returns null, and nothing is shown.
    private void OnScriptDialogOpening(object? sender, CoreWebView2ScriptDialogOpeningEventArgs e) =>
        Interlocked.Increment(ref _suppressedDialogs);

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        // Other kinds (GPU, utility, a frame's process, unresponsive) are not fatal to the page in M3.
        if (e.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.RenderProcessExited
            or CoreWebView2ProcessFailedKind.BrowserProcessExited))
        {
            return;
        }

        var error = new WebRendererException($"A WebView2 process exited ({e.ProcessFailedKind}).");
        _crashed.TrySetResult(error);
        // Signal a running hook directly; ReportFailureAsync waits for the gate that hook holds.
        _load?.TrySetException(error);
        _ = ReportFailureAsync(error);
    }

    private void Unsubscribe(CoreWebView2 core)
    {
        core.NavigationStarting -= OnNavigationStarting;
        core.FrameNavigationStarting -= OnFrameNavigationStarting;
        core.NavigationCompleted -= OnNavigationCompleted;
        core.NewWindowRequested -= OnNewWindowRequested;
        core.DownloadStarting -= OnDownloadStarting;
        core.PermissionRequested -= OnPermissionRequested;
        core.ScreenCaptureStarting -= OnScreenCaptureStarting;
        core.LaunchingExternalUriScheme -= OnLaunchingExternalUriScheme;
        core.ScriptDialogOpening -= OnScriptDialogOpening;
        core.ProcessFailed -= OnProcessFailed;
    }

    private void CloseController()
    {
        var controller = _controller;
        _controller = null;
        _core = null;
        if (controller is not null)
            _provider.CloseController(controller);
    }

    private (CoreWebView2Controller Controller, CoreWebView2 Core) EnsureReady()
    {
        EnsureSurface();
        if (_crashed.Task.IsCompleted)
            throw new WebRendererException("The WebView2 process exited.", _crashed.Task.Result);
        if (_controller is not { } controller || _core is not { } core)
            throw new InvalidOperationException("The renderer has no WebView2 controller.");
        return (controller, core);
    }

    private void EnsureSurface()
    {
        if (!NativeWindow.IsOwnedByCurrentThread(_surface.Handle))
            throw new WebRendererException("The host window no longer exists or belongs to another thread.");
    }

    private void ApplySize(RenderSize size)
    {
        var controller = _controller!;
        controller.RasterizationScale = size.DpiScale;
        controller.Bounds = new Rectangle(0, 0, size.Width, size.Height);
    }

    private void TryStop()
    {
        try
        {
            _core?.Stop();
        }
        catch (Exception)
        {
            // The controller may already be closed.
        }
    }

    private async Task AwaitOrCrash(Task task, CancellationToken cancellationToken)
    {
        var waited = task.WaitAsync(cancellationToken);
        if (await Task.WhenAny(waited, _crashed.Task) == _crashed.Task)
        {
            _ = waited.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw new WebRendererException("The WebView2 process exited.", _crashed.Task.Result);
        }

        await waited;
    }

    private UiSwitch SwitchToUi() => new(this);

    /// <summary>Continues on the surface's UI thread; completes synchronously when already there.</summary>
    private readonly struct UiSwitch(WebRenderer owner) : ICriticalNotifyCompletion
    {
        public UiSwitch GetAwaiter() => this;

        public bool IsCompleted =>
            owner._uiThreadId != 0 && Environment.CurrentManagedThreadId == owner._uiThreadId;

        public void GetResult()
        {
        }

        public void OnCompleted(Action continuation) =>
            owner._surface.UiContext.Post(static state => ((Action)state!)(), continuation);

        public void UnsafeOnCompleted(Action continuation) => OnCompleted(continuation);
    }
}
