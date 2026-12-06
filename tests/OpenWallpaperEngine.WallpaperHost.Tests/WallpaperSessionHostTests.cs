using OpenWallpaperEngine.Core.Models;
using OpenWallpaperEngine.Core.Rendering;
using OpenWallpaperEngine.WallpaperHost.Hosting;
using OpenWallpaperEngine.WallpaperHost.Web;
using Xunit;

namespace OpenWallpaperEngine.WallpaperHost.Tests;

/// <summary>Session start/stop with stand-in renderers; no WebView2 environment is created.</summary>
public sealed class WallpaperSessionHostTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly RendererContext StubContext = new(
        new WallpaperManifest { Id = "stub", Type = "web", EntryPath = @"C:\stub\index.html" },
        new MonitorInfo("STUB", 0, 0, 10, 10, 1.0, true));

    private static ShutdownCoordinator NewCoordinator() =>
        new(new WebViewEnvironmentProvider(Path.Combine(Path.GetTempPath(), "OpenWallpaperEngine.Tests", Guid.NewGuid().ToString("N"))));

    [Fact]
    public async Task Start_ReturnsRunningRendererThatShutdownDisposes()
    {
        var coordinator = NewCoordinator();
        var renderer = new TestRenderer();
        var host = new WallpaperSessionHost(new Factory(_ => renderer), coordinator);

        var started = await host.StartAsync(StubContext);

        Assert.Same(renderer, started);
        Assert.Equal(RendererState.Running, renderer.State);
        Assert.True((await coordinator.ShutdownAsync().WaitAsync(Timeout)).IsClean);
        Assert.Equal(RendererState.Disposed, renderer.State); // It was registered.
    }

    [Fact]
    public async Task Start_WhenInitializeFails_DisposesAndRethrows()
    {
        var renderer = new TestRenderer(_ => throw new WebRendererException("boom"));
        var host = new WallpaperSessionHost(new Factory(_ => renderer), NewCoordinator());

        var error = await Assert.ThrowsAsync<WebRendererException>(() => host.StartAsync(StubContext));

        Assert.Equal("boom", error.Message);
        Assert.Equal(RendererState.Disposed, renderer.State);
        Assert.Equal(1, renderer.DisposeCount);
    }

    [Fact]
    public async Task Start_WhenShutdownBeginsWhileFactoryCreates_DisposesAndRefuses()
    {
        var coordinator = NewCoordinator();
        var renderer = new TestRenderer();
        Task<ShutdownReport>? shutdown = null;
        var host = new WallpaperSessionHost(new Factory(_ =>
        {
            shutdown = coordinator.ShutdownAsync(); // Shutdown starts before the renderer can be registered.
            return renderer;
        }), coordinator);

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(StubContext));

        Assert.Equal(RendererState.Disposed, renderer.State);
        Assert.Equal(0, renderer.InitializeCount);
        Assert.True((await shutdown!.WaitAsync(Timeout)).IsClean);
    }

    [Fact]
    public async Task Start_WhenShutdownBeginsDuringInitialize_CancelsAndDisposesOnce()
    {
        var coordinator = NewCoordinator();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renderer = new TestRenderer(async token =>
        {
            entered.SetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
        });
        var host = new WallpaperSessionHost(new Factory(_ => renderer), coordinator);

        var start = host.StartAsync(StubContext);
        await entered.Task.WaitAsync(Timeout);
        var report = await coordinator.ShutdownAsync().WaitAsync(Timeout);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(Timeout));
        Assert.True(report.IsClean);
        Assert.Equal(RendererState.Disposed, renderer.State);
        Assert.Equal(1, renderer.DisposeCount);
    }

    [Fact]
    public async Task Stop_FromWindowCloseFailureAndShutdownAtOnce_DisposesOnce()
    {
        var coordinator = NewCoordinator();
        var renderer = new TestRenderer();
        var host = new WallpaperSessionHost(new Factory(_ => renderer), coordinator);
        await host.StartAsync(StubContext);

        // Window Closing, a Failed handler and app shutdown can all ask to stop the same renderer.
        await Task.WhenAll(host.StopAsync(renderer), host.StopAsync(renderer), coordinator.ShutdownAsync())
            .WaitAsync(Timeout);
        await host.StopAsync(renderer);

        Assert.Equal(1, renderer.DisposeCount);
        Assert.Equal(RendererState.Disposed, renderer.State);
    }

    private sealed class Factory(Func<RendererContext, IWallpaperRenderer> create) : IRendererFactory
    {
        public bool IsSupported(string? wallpaperType) => true;

        public IWallpaperRenderer Create(RendererContext context) => create(context);
    }

    private sealed class TestRenderer(Func<CancellationToken, Task>? initialize = null) : WallpaperRendererBase(StubContext)
    {
        private int _disposeCount;
        private int _initializeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public int InitializeCount => Volatile.Read(ref _initializeCount);

        protected override Task OnInitializeAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _initializeCount);
            return initialize?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }

        protected override Task OnLoadAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        protected override ValueTask OnDisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return ValueTask.CompletedTask;
        }
    }
}
