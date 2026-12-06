using System.Windows.Interop;
using OpenWallpaperEngine.Core.Rendering;
using OpenWallpaperEngine.Platform.Windows.Windowing;
using OpenWallpaperEngine.WallpaperHost.Hosting;
using OpenWallpaperEngine.WallpaperHost.Tests.Support;
using OpenWallpaperEngine.WallpaperHost.Web;
using Xunit;

namespace OpenWallpaperEngine.WallpaperHost.Tests;

/// <summary>The App's composition (factory → <see cref="WallpaperSessionHost"/> → coordinator) against the real WebView2 Runtime.</summary>
[Collection(WebView2Collection.Name)]
public sealed class WallpaperSessionHostIntegrationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private const string Page = "<!doctype html><title>ok</title><body>wallpaper</body>";

    [WebView2Fact]
    public async Task TwoSessions_RunIndependentlyAndShutDownClean()
    {
        using var first = new TestPackage("first-wallpaper", Page);
        using var second = new TestPackage("second-wallpaper", Page);
        await using var host = await StaHost.StartAsync();
        // Two monitors' windows on one UI thread, like the App.
        var secondWindow = await host.Run(() => new HwndSource(new HwndSourceParameters("second", 640, 360)
        {
            WindowStyle = unchecked((int)0x80000000) // WS_POPUP, never shown.
        }));
        var surfaces = new Dictionary<RendererContext, WebViewSurface>();
        var (firstContext, secondContext) = (first.CreateContext(), second.CreateContext());
        surfaces[firstContext] = host.Surface;
        surfaces[secondContext] = new WebViewSurface(secondWindow.Handle, host.Context);
        var provider = new WebViewEnvironmentProvider(first.UserDataFolder);
        var coordinator = new ShutdownCoordinator(provider);
        var sessions = new WallpaperSessionHost(
            new RendererFactory([new WebRendererProvider(provider, context => surfaces[context])]), coordinator);

        var a = (WebRenderer)await host.RunAsync(() => sessions.StartAsync(firstContext)).WaitAsync(Timeout);
        var b = (WebRenderer)await host.RunAsync(() => sessions.StartAsync(secondContext)).WaitAsync(Timeout);
        Assert.Equal(RendererState.Running, a.State);
        Assert.Equal(RendererState.Running, b.State);
        Assert.NotEqual(a.Origin, b.Origin);

        // Resize to the window's measured client pixels and DPI, as the App does.
        var (width, height, scale) = await host.Run(() =>
            NativeWindow.TryGetClientSize(secondWindow.Handle, out var w, out var h) ? (w, h, NativeWindow.GetDpiScale(secondWindow.Handle)) : default);
        Assert.Equal((640, 360), (width, height));
        await host.RunAsync(() => b.ResizeAsync(new RenderSize(width, height, scale)));
        var viewport = await host.RunAsync(() => PageScript.EvalAsync(b.CoreWebView!, "return [innerWidth, innerHeight];"));
        Assert.InRange(viewport[0].GetDouble(), width / scale - 1, width / scale + 1);
        Assert.InRange(viewport[1].GetDouble(), height / scale - 1, height / scale + 1);

        await host.RunAsync(() => b.PauseAsync());
        Assert.Equal(RendererState.Paused, b.State);
        await host.RunAsync(() => b.ResumeAsync());
        Assert.Equal(RendererState.Running, b.State);

        await host.RunAsync(() => sessions.StopAsync(a)).WaitAsync(Timeout);
        Assert.Equal(RendererState.Disposed, a.State);
        Assert.Equal(RendererState.Running, b.State);
        var title = await host.RunAsync(() => PageScript.EvalAsync(b.CoreWebView!, "return document.title;"));
        Assert.Equal("ok", title.GetString());

        var report = await host.RunAsync(() => coordinator.ShutdownAsync()).WaitAsync(Timeout);
        Assert.True(report.IsClean, report.ToString());
        Assert.True(report.BrowserProcessExited, "Browser process did not exit within the timeout.");
        Assert.Equal(RendererState.Disposed, b.State);
        await host.Run(() => { secondWindow.Dispose(); return 0; });
        Assert.Empty(host.DispatcherErrors);
    }

    [WebView2Fact]
    public async Task Shutdown_WhileSessionStartCreatesTheController_StartFailsAndShutdownEndsClean()
    {
        using var package = new TestPackage(Page);
        await using var host = await StaHost.StartAsync();
        var provider = new WebViewEnvironmentProvider(package.UserDataFolder);
        var coordinator = new ShutdownCoordinator(provider);
        var sessions = new WallpaperSessionHost(
            new RendererFactory([new WebRendererProvider(provider, _ => host.Surface)]), coordinator);
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        provider.AfterControllerCreated = async () =>
        {
            entered.TrySetResult();
            await gate.Task;
        };

        var start = host.RunAsync(() => sessions.StartAsync(package.CreateContext()));
        await entered.Task.WaitAsync(Timeout);
        var shutdown = host.RunAsync(() => coordinator.ShutdownAsync());
        await Task.Delay(300);
        Assert.False(shutdown.IsCompleted); // Waits for the controller it cannot cancel.

        gate.SetResult();
        var report = await shutdown.WaitAsync(Timeout);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(Timeout));
        Assert.True(report.IsClean, report.ToString());
        Assert.Equal(0, provider.PendingCreations);
        Assert.Empty(host.DispatcherErrors);
    }

    [Fact]
    public async Task NativeWindow_ReportsClientPixelsAndDpiOfTheWindow()
    {
        await using var host = await StaHost.StartAsync();

        var (ok, width, height, scale, wpfScale) = await host.Run(() =>
        {
            var found = NativeWindow.TryGetClientSize(host.Handle, out var w, out var h);
            var source = HwndSource.FromHwnd(host.Handle);
            return (found, w, h, NativeWindow.GetDpiScale(host.Handle), source.CompositionTarget.TransformToDevice.M11);
        });

        Assert.True(ok);
        Assert.Equal((800, 600), (width, height)); // WS_POPUP: no frame, so client = window size.
        Assert.Equal(wpfScale, scale, 3);

        await host.DestroyWindowAsync();
        var gone = await host.Run(() => (NativeWindow.TryGetClientSize(host.Handle, out _, out _), NativeWindow.GetDpiScale(host.Handle)));
        Assert.Equal((false, 0.0), gone);
    }
}
