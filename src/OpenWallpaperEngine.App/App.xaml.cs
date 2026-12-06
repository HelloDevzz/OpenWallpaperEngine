using System.Runtime.CompilerServices;
using System.Windows;
using OpenWallpaperEngine.Core.Rendering;
using OpenWallpaperEngine.WallpaperHost.Hosting;
using OpenWallpaperEngine.WallpaperHost.Web;

namespace OpenWallpaperEngine;

public partial class App : Application
{
    // Each preview window lends its HWND to the renderer created for its context.
    private readonly ConditionalWeakTable<RendererContext, WebViewSurface> _surfaces = new();

    public App()
    {
        var webViews = new WebViewEnvironmentProvider(WebViewEnvironmentProvider.DefaultUserDataFolder);
        Coordinator = new ShutdownCoordinator(webViews);
        var factory = new RendererFactory(
            [new WebRendererProvider(webViews, context => _surfaces.TryGetValue(context, out var surface) ? surface : null!)]);
        Sessions = new WallpaperSessionHost(factory, Coordinator);
    }

    public static new App Current => (App)Application.Current;

    internal ShutdownCoordinator Coordinator { get; }

    internal WallpaperSessionHost Sessions { get; }

    internal const string ForceExitTitle = "Force exit (unsafe)";

    internal const string ForceExitWarning =
        "This is an unsafe exit: WebView2 browser processes may keep running and web data may not be saved.";

    private volatile bool _isExiting;
    private int _askingForceExit;

    /// <summary>True once renderers are disposed (or the user forced exit) and windows may close without waiting.</summary>
    internal bool IsExiting { get => _isExiting; set => _isExiting = value; }

    /// <summary>
    /// Shows <paramref name="ask"/> unless another force-exit question is open or the app is already exiting.
    /// On Yes records the forced exit; the caller then ends the process. Callable from any thread.
    /// </summary>
    internal bool ConfirmForceExit(Func<MessageBoxResult> ask)
    {
        if (Interlocked.CompareExchange(ref _askingForceExit, 1, 0) != 0)
            return false;
        try
        {
            if (IsExiting || ask() != MessageBoxResult.Yes || IsExiting)
                return false;
            // Normal shutdown may have reached ReadyToExit while the dialog was open; it then finishes the exit itself.
            if (Coordinator.ForceExit().State != ShutdownState.ForcedExit)
                return false;
            IsExiting = true;
            return true;
        }
        finally
        {
            Volatile.Write(ref _askingForceExit, 0);
        }
    }

    internal void LendSurface(RendererContext context, WebViewSurface surface) => _surfaces.AddOrUpdate(context, surface);
}
