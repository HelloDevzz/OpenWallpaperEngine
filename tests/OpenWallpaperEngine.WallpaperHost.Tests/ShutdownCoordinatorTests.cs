using OpenWallpaperEngine.Core.Models;
using OpenWallpaperEngine.Core.Rendering;
using OpenWallpaperEngine.WallpaperHost.Hosting;
using OpenWallpaperEngine.WallpaperHost.Web;
using Xunit;

namespace OpenWallpaperEngine.WallpaperHost.Tests;

/// <summary>Shutdown ordering with stand-in renderers; no WebView2 environment is created.</summary>
public sealed class ShutdownCoordinatorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed class StubRenderer() : WallpaperRendererBase(new RendererContext(
        new WallpaperManifest { Id = "stub", Type = "web", EntryPath = @"C:\stub\index.html" },
        new MonitorInfo("STUB", 0, 0, 10, 10, 1.0, true)))
    {
        protected override Task OnInitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        protected override Task OnLoadAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static WebViewEnvironmentProvider NewProvider() =>
        new(Path.Combine(Path.GetTempPath(), "OpenWallpaperEngine.Tests", Guid.NewGuid().ToString("N")));

    [Fact]
    public async Task Shutdown_VisitsEveryPhaseInOrderAndEndsClean()
    {
        var coordinator = new ShutdownCoordinator(NewProvider());
        var renderers = new[] { new StubRenderer(), new StubRenderer() };
        foreach (var renderer in renderers)
        {
            await renderer.InitializeAsync();
            Assert.True(coordinator.TryRegister(renderer));
        }

        var seen = new List<ShutdownState>();
        coordinator.StateChanged += (_, report) => seen.Add(report.State);

        var report = await coordinator.ShutdownAsync().WaitAsync(Timeout);

        Assert.Equal(
            [ShutdownState.Draining, ShutdownState.DisposingRenderers, ShutdownState.ReleasingProfiles,
             ShutdownState.AwaitingCreations, ShutdownState.AwaitingBrowserExit, ShutdownState.ReadyToExit],
            seen);
        Assert.True(report.IsClean);
        Assert.True(report.BrowserProcessExited); // No environment was ever created.
        Assert.All(renderers, r => Assert.Equal(RendererState.Disposed, r.State));
    }

    [Fact]
    public async Task Shutdown_RefusesNewRenderersAndIsIdempotent()
    {
        var coordinator = new ShutdownCoordinator(NewProvider());

        var first = coordinator.ShutdownAsync();
        var second = coordinator.ShutdownAsync();

        Assert.Same(first, second);
        Assert.False(coordinator.TryRegister(new StubRenderer()));
        await first.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Shutdown_WaitsForSlowRendererAndOnlyWarns()
    {
        var coordinator = new ShutdownCoordinator(NewProvider(), new ShutdownOptions { WarningDelay = TimeSpan.FromMilliseconds(100) });
        var gate = new TaskCompletionSource();
        var blocking = new BlockingRenderer(gate.Task);
        await blocking.InitializeAsync();
        coordinator.TryRegister(blocking);
        var warning = new TaskCompletionSource<ShutdownReport>();
        coordinator.Warning += (_, report) => warning.TrySetResult(report);

        var shutdown = coordinator.ShutdownAsync();
        var warned = await warning.Task.WaitAsync(Timeout);

        Assert.Equal(ShutdownState.DisposingRenderers, warned.State);
        Assert.Equal(1, warned.RenderersRemaining);
        await Task.Delay(200);
        Assert.False(shutdown.IsCompleted);
        Assert.Equal(ShutdownState.DisposingRenderers, coordinator.State);

        gate.SetResult();
        var report = await shutdown.WaitAsync(Timeout);
        Assert.True(report.IsClean);
    }

    [Fact]
    public async Task ForceExit_ReportsUnsafeStateWithoutExiting()
    {
        var coordinator = new ShutdownCoordinator(NewProvider());
        var gate = new TaskCompletionSource();
        var blocking = new BlockingRenderer(gate.Task);
        await blocking.InitializeAsync();
        coordinator.TryRegister(blocking);
        var shutdown = coordinator.ShutdownAsync();

        var forced = coordinator.ForceExit();

        Assert.Equal(ShutdownState.ForcedExit, forced.State);
        Assert.Equal(1, forced.RenderersRemaining);
        Assert.False(forced.IsClean);

        gate.SetResult();
        var final = await shutdown.WaitAsync(Timeout);
        Assert.Equal(ShutdownState.ForcedExit, final.State); // Never upgraded to a safe exit.
        Assert.False(final.IsClean);
    }

    [Fact]
    public async Task ForceExit_AfterReadyToExit_KeepsSafeState()
    {
        // The user answers Yes after normal shutdown already finished: the app must take the normal exit path.
        var coordinator = new ShutdownCoordinator(NewProvider());
        await coordinator.ShutdownAsync().WaitAsync(Timeout);

        var forced = coordinator.ForceExit();

        Assert.Equal(ShutdownState.ReadyToExit, forced.State);
        Assert.True(forced.IsClean);
        Assert.Equal(ShutdownState.ReadyToExit, coordinator.State);
    }

    [Fact]
    public async Task Unregistered_RendererIsNotDisposedByShutdown()
    {
        var coordinator = new ShutdownCoordinator(NewProvider());
        var renderer = new StubRenderer();
        await renderer.InitializeAsync();
        coordinator.TryRegister(renderer);
        coordinator.Unregister(renderer);

        await coordinator.ShutdownAsync().WaitAsync(Timeout);

        Assert.Equal(RendererState.Ready, renderer.State);
        await renderer.DisposeAsync();
    }

    private sealed class BlockingRenderer(Task gate) : WallpaperRendererBase(new RendererContext(
        new WallpaperManifest { Id = "blocking", Type = "web", EntryPath = @"C:\stub\index.html" },
        new MonitorInfo("STUB", 0, 0, 10, 10, 1.0, true)))
    {
        protected override Task OnInitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        protected override Task OnLoadAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        protected override async ValueTask OnDisposeAsync() => await gate;
    }
}
