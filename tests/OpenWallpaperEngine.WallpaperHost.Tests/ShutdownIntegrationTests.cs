using OpenWallpaperEngine.WallpaperHost.Hosting;
using OpenWallpaperEngine.WallpaperHost.Tests.Support;
using OpenWallpaperEngine.WallpaperHost.Web;
using Xunit;

namespace OpenWallpaperEngine.WallpaperHost.Tests;

/// <summary>Shutdown while WebView2 controller creation is held open by the provider's test seam.</summary>
/// <remarks>
/// The seam holds a controller after the runtime created it and before the caller receives it, so from the
/// caller's side creation is still in progress. It does not slow the runtime's own creation.
/// </remarks>
[Collection(WebView2Collection.Name)]
public sealed class ShutdownIntegrationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private const string Page = "<!doctype html><title>ok</title>";

    [WebView2Fact]
    public async Task Shutdown_DuringRendererInitialize_KeepsDispatcherUntilControllerClosed()
    {
        using var package = new TestPackage(Page);
        await using var host = await StaHost.StartAsync();
        var provider = new WebViewEnvironmentProvider(package.UserDataFolder);
        var coordinator = new ShutdownCoordinator(provider);
        var renderer = new WebRenderer(package.CreateContext(), host.Surface, provider);
        Assert.True(coordinator.TryRegister(renderer));
        var (gate, entered) = HoldCreation(provider);

        var init = renderer.InitializeAsync();
        await entered.Task.WaitAsync(Timeout);
        var shutdown = host.RunAsync(() => coordinator.ShutdownAsync());
        await WaitForStateAsync(coordinator, ShutdownState.DisposingRenderers);
        await Task.Delay(300);

        var during = coordinator.GetReport();
        Assert.Equal(ShutdownState.DisposingRenderers, during.State);
        Assert.Equal(1, during.PendingCreations);
        Assert.Equal(1, during.RenderersRemaining);
        Assert.False(shutdown.IsCompleted);
        Assert.False(host.Dispatcher.HasShutdownStarted);

        gate.SetResult();
        var final = await shutdown.WaitAsync(Timeout);

        Assert.True(final.IsClean, final.ToString());
        Assert.True(final.BrowserProcessExited, "Browser process did not exit within the timeout.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => init.WaitAsync(Timeout));
        Assert.Empty(host.DispatcherErrors);
    }

    [WebView2Fact]
    public async Task Shutdown_WithUnownedCreation_WaitsInAwaitingCreationsAndWarns()
    {
        using var package = new TestPackage(Page);
        await using var host = await StaHost.StartAsync();
        var provider = new WebViewEnvironmentProvider(package.UserDataFolder);
        var coordinator = new ShutdownCoordinator(provider, new ShutdownOptions { WarningDelay = TimeSpan.FromMilliseconds(200) });
        var warning = new TaskCompletionSource<ShutdownReport>();
        coordinator.Warning += (_, report) => warning.TrySetResult(report);
        var (gate, entered) = HoldCreation(provider);

        var creation = host.RunAsync(() => provider.CreateControllerAsync(host.Handle));
        await entered.Task.WaitAsync(Timeout);
        var shutdown = host.RunAsync(() => coordinator.ShutdownAsync());

        var warned = await warning.Task.WaitAsync(Timeout);
        Assert.Equal(ShutdownState.AwaitingCreations, warned.State);
        Assert.Equal(1, warned.PendingCreations);

        gate.SetResult();
        var controller = await creation.WaitAsync(Timeout);
        await Task.Delay(300);
        // Created but still open: shutdown must keep waiting, a timeout is not permission to exit.
        Assert.Equal(ShutdownState.AwaitingCreations, coordinator.State);
        Assert.False(shutdown.IsCompleted);

        await host.Run(() => { provider.CloseController(controller); return 0; });
        var final = await shutdown.WaitAsync(Timeout);
        Assert.True(final.IsClean, final.ToString());
        Assert.True(final.BrowserProcessExited, "Browser process did not exit within the timeout.");
    }

    private static (TaskCompletionSource Gate, TaskCompletionSource Entered) HoldCreation(WebViewEnvironmentProvider provider)
    {
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        provider.AfterControllerCreated = async () =>
        {
            entered.TrySetResult();
            await gate.Task;
        };
        return (gate, entered);
    }

    private static async Task WaitForStateAsync(ShutdownCoordinator coordinator, ShutdownState state)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (coordinator.State != state)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Shutdown stayed in {coordinator.State}.");
            await Task.Delay(20);
        }
    }
}
