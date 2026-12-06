using OpenWallpaperEngine.Core.Rendering;
using Xunit;

namespace OpenWallpaperEngine.Core.Tests.Rendering;

public sealed class RendererLifecycleTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly RenderSize Size = new(2560, 1440, 1.5);

    // ---- Happy path ----

    [Fact]
    public void NewRenderer_IsCreatedWithContext()
    {
        var context = FakeRenderer.CreateContext();
        var renderer = new FakeRenderer(context);

        Assert.Equal(RendererState.Created, renderer.State);
        Assert.Same(context, renderer.Context);
        Assert.Null(renderer.LastError);
        Assert.Empty(renderer.Calls);
    }

    [Fact]
    public async Task FullLifecycle_FollowsDocumentedStates()
    {
        var renderer = new FakeRenderer();

        await renderer.InitializeAsync();
        Assert.Equal(RendererState.Ready, renderer.State);
        await renderer.LoadAsync();
        Assert.Equal(RendererState.Running, renderer.State);
        await renderer.PauseAsync();
        Assert.Equal(RendererState.Paused, renderer.State);
        await renderer.ResumeAsync();
        Assert.Equal(RendererState.Running, renderer.State);
        await renderer.ResizeAsync(Size);
        Assert.Equal(RendererState.Running, renderer.State);
        await renderer.DisposeAsync();
        Assert.Equal(RendererState.Disposed, renderer.State);

        Assert.Equal(
            [RendererState.Initializing, RendererState.Ready, RendererState.Loading, RendererState.Running,
             RendererState.Paused, RendererState.Running, RendererState.Disposed],
            renderer.StatesSeen);
        Assert.Equal(["Initialize", "Load", "Pause", "Resume", "Resize", "Dispose"], renderer.Calls);
        Assert.Equal(Size, renderer.LastSize);
        Assert.Null(renderer.LastError);
        Assert.All(renderer.Transitions, t => Assert.Null(t.Error));
        Assert.Equal(RendererState.Created, renderer.Transitions[0].Previous);
    }

    [Fact]
    public async Task Pause_WhenAlreadyPaused_IsNoOp()
    {
        var renderer = await StartedAsync();
        await renderer.PauseAsync();

        await renderer.PauseAsync();

        Assert.Equal(RendererState.Paused, renderer.State);
        Assert.Single(renderer.Calls, "Pause");
    }

    [Fact]
    public async Task Resume_WhenAlreadyRunning_IsNoOp()
    {
        var renderer = await StartedAsync();

        await renderer.ResumeAsync();

        Assert.Equal(RendererState.Running, renderer.State);
        Assert.DoesNotContain("Resume", renderer.Calls);
    }

    [Theory]
    [InlineData(RendererState.Ready)]
    [InlineData(RendererState.Running)]
    [InlineData(RendererState.Paused)]
    public async Task Resize_IsAllowedAndKeepsState(RendererState state)
    {
        var renderer = await InStateAsync(state);

        await renderer.ResizeAsync(Size);

        Assert.Equal(state, renderer.State);
        Assert.Equal(Size, renderer.LastSize);
    }

    [Theory]
    [InlineData(0, 1080, 1.0)]
    [InlineData(1920, 0, 1.0)]
    [InlineData(-1, 1080, 1.0)]
    [InlineData(1920, 1080, 0.0)]
    [InlineData(1920, 1080, -1.0)]
    [InlineData(1920, 1080, double.NaN)]
    [InlineData(1920, 1080, double.PositiveInfinity)]
    public async Task Resize_RejectsInvalidSize(int width, int height, double dpi)
    {
        var renderer = await StartedAsync();

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = renderer.ResizeAsync(new RenderSize(width, height, dpi)); });

        Assert.Equal(RendererState.Running, renderer.State);
        Assert.DoesNotContain("Resize", renderer.Calls);
    }

    // ---- Invalid transitions ----

    [Theory]
    [InlineData(RendererState.Created, "Load")]
    [InlineData(RendererState.Created, "Pause")]
    [InlineData(RendererState.Created, "Resume")]
    [InlineData(RendererState.Created, "Resize")]
    [InlineData(RendererState.Ready, "Initialize")]
    [InlineData(RendererState.Ready, "Pause")]
    [InlineData(RendererState.Ready, "Resume")]
    [InlineData(RendererState.Running, "Initialize")]
    [InlineData(RendererState.Running, "Load")]
    [InlineData(RendererState.Paused, "Initialize")]
    [InlineData(RendererState.Paused, "Load")]
    [InlineData(RendererState.Failed, "Initialize")]
    [InlineData(RendererState.Failed, "Load")]
    [InlineData(RendererState.Failed, "Pause")]
    [InlineData(RendererState.Failed, "Resume")]
    [InlineData(RendererState.Failed, "Resize")]
    public async Task InvalidTransition_ThrowsAndLeavesStateUnchanged(RendererState state, string operation)
    {
        var renderer = await InStateAsync(state);
        var callsBefore = renderer.Calls.Count;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Invoke(renderer, operation));

        Assert.Contains(state.ToString(), ex.Message);
        Assert.Equal(state, renderer.State);
        Assert.Equal(callsBefore, renderer.Calls.Count);
    }

    // ---- Disposal ----

    [Theory]
    [InlineData("Initialize")]
    [InlineData("Load")]
    [InlineData("Pause")]
    [InlineData("Resume")]
    [InlineData("Resize")]
    public async Task AfterDispose_EveryOperationThrowsObjectDisposed(string operation)
    {
        var renderer = await StartedAsync();
        await renderer.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => Invoke(renderer, operation));
        Assert.Equal(RendererState.Disposed, renderer.State);
    }

    [Theory]
    [InlineData(RendererState.Created)]
    [InlineData(RendererState.Ready)]
    [InlineData(RendererState.Running)]
    [InlineData(RendererState.Paused)]
    [InlineData(RendererState.Failed)]
    public async Task Dispose_FromAnyStateReleasesResourcesOnce(RendererState state)
    {
        var renderer = await InStateAsync(state);

        await renderer.DisposeAsync();
        await renderer.DisposeAsync();

        Assert.Equal(RendererState.Disposed, renderer.State);
        Assert.Single(renderer.Calls, "Dispose");
    }

    [Fact]
    public async Task Dispose_ConcurrentCallsAllWaitForTheSingleDisposal()
    {
        var release = new TaskCompletionSource();
        var renderer = new FakeRenderer { Behavior = (op, _) => op == "Dispose" ? release.Task : Task.CompletedTask };

        var first = renderer.DisposeAsync().AsTask();
        var second = renderer.DisposeAsync().AsTask();
        await Task.Delay(50);
        Assert.False(second.IsCompleted);

        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(Timeout);

        Assert.Single(renderer.Calls, "Dispose");
        Assert.Equal(RendererState.Disposed, renderer.State);
    }

    [Fact]
    public async Task Dispose_ErrorIsRecordedNotThrown()
    {
        var failure = new IOException("cleanup failed");
        var renderer = new FakeRenderer { Behavior = (op, _) => op == "Dispose" ? throw failure : Task.CompletedTask };

        await renderer.DisposeAsync();

        Assert.Equal(RendererState.Disposed, renderer.State);
        Assert.Same(failure, renderer.LastError);
        Assert.Same(failure, renderer.Transitions[^1].Error);
    }

    [Fact]
    public async Task Dispose_CancelsRunningLoadAndSkipsFailedState()
    {
        var loadStarted = new TaskCompletionSource();
        var renderer = new FakeRenderer
        {
            Behavior = async (op, token) =>
            {
                if (op != "Load") return;
                loadStarted.SetResult();
                await Task.Delay(System.Threading.Timeout.Infinite, token);
            }
        };
        await renderer.InitializeAsync();
        var load = renderer.LoadAsync();
        await loadStarted.Task.WaitAsync(Timeout);

        await renderer.DisposeAsync().AsTask().WaitAsync(Timeout);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load);
        Assert.Equal(RendererState.Disposed, renderer.State);
        Assert.DoesNotContain(RendererState.Failed, renderer.StatesSeen);
        Assert.Equal("Dispose", renderer.Calls[^1]);
    }

    [Fact]
    public async Task Dispose_FailsOperationsStillWaitingForTheirTurn()
    {
        var release = new TaskCompletionSource();
        var renderer = new FakeRenderer { Behavior = (op, _) => op == "Initialize" ? release.Task : Task.CompletedTask };
        var initialize = renderer.InitializeAsync();
        var queuedLoad = renderer.LoadAsync();

        var dispose = renderer.DisposeAsync().AsTask();
        release.SetResult();
        await dispose.WaitAsync(Timeout);

        await initialize.WaitAsync(Timeout);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queuedLoad);
        Assert.DoesNotContain("Load", renderer.Calls);
        Assert.Equal(RendererState.Disposed, renderer.State);
    }

    // ---- Errors ----

    [Theory]
    [InlineData("Initialize", RendererState.Created)]
    [InlineData("Load", RendererState.Ready)]
    [InlineData("Pause", RendererState.Running)]
    [InlineData("Resume", RendererState.Paused)]
    [InlineData("Resize", RendererState.Running)]
    public async Task HookFailure_MovesToFailedAndRethrows(string operation, RendererState from)
    {
        var failure = new InvalidDataException("boom");
        var renderer = await InStateAsync(from);
        renderer.Behavior = (op, _) => op == operation ? throw failure : Task.CompletedTask;

        var thrown = await Assert.ThrowsAsync<InvalidDataException>(() => Invoke(renderer, operation));

        Assert.Same(failure, thrown);
        Assert.Equal(RendererState.Failed, renderer.State);
        Assert.Same(failure, renderer.LastError);
        var last = renderer.Transitions[^1];
        Assert.Equal(RendererState.Failed, last.Current);
        Assert.Same(failure, last.Error);

        await renderer.DisposeAsync();
        Assert.Equal(RendererState.Disposed, renderer.State);
        Assert.Equal("Dispose", renderer.Calls[^1]);
    }

    [Fact]
    public async Task FaultyStateChangedHandler_DoesNotBreakLifecycle()
    {
        var renderer = new FakeRenderer();
        renderer.StateChanged += (_, _) => throw new InvalidOperationException("bad handler");

        await renderer.InitializeAsync();
        await renderer.LoadAsync();

        Assert.Equal(RendererState.Running, renderer.State);
        Assert.Null(renderer.LastError);
    }

    // ---- Cancellation ----

    [Theory]
    [InlineData("Initialize", RendererState.Created)]
    [InlineData("Load", RendererState.Ready)]
    [InlineData("Pause", RendererState.Running)]
    [InlineData("Resume", RendererState.Paused)]
    [InlineData("Resize", RendererState.Running)]
    public async Task PreCancelledToken_ThrowsWithoutCallingHookOrChangingState(string operation, RendererState from)
    {
        var renderer = await InStateAsync(from);
        var callsBefore = renderer.Calls.Count;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Invoke(renderer, operation, new CancellationToken(canceled: true)));

        Assert.Equal(from, renderer.State);
        Assert.Equal(callsBefore, renderer.Calls.Count);
    }

    [Theory]
    [InlineData("Initialize", RendererState.Created)]
    [InlineData("Load", RendererState.Ready)]
    public async Task CancellationWhileRunning_MovesToFailed(string operation, RendererState from)
    {
        var started = new TaskCompletionSource();
        var renderer = await InStateAsync(from);
        renderer.Behavior = async (op, token) =>
        {
            if (op != operation) return;
            started.SetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
        };
        using var cts = new CancellationTokenSource();

        var task = Invoke(renderer, operation, cts.Token);
        await started.Task.WaitAsync(Timeout);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Timeout));
        Assert.Equal(RendererState.Failed, renderer.State);
        Assert.IsAssignableFrom<OperationCanceledException>(renderer.LastError);
    }

    [Fact]
    public async Task CancellationWhileQueued_DoesNotAffectRunningOperation()
    {
        var release = new TaskCompletionSource();
        var renderer = new FakeRenderer { Behavior = (op, _) => op == "Initialize" ? release.Task : Task.CompletedTask };
        using var cts = new CancellationTokenSource();
        var initialize = renderer.InitializeAsync();
        var queuedLoad = renderer.LoadAsync(cts.Token);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedLoad.WaitAsync(Timeout));
        release.SetResult();
        await initialize.WaitAsync(Timeout);

        Assert.Equal(RendererState.Ready, renderer.State);
        Assert.DoesNotContain("Load", renderer.Calls);
    }

    // ---- Concurrency ----

    [Fact]
    public async Task ConcurrentCalls_AreSerialized()
    {
        var release = new TaskCompletionSource();
        var renderer = new FakeRenderer();
        await renderer.InitializeAsync();
        renderer.Behavior = (op, _) => op == "Load" ? release.Task : Task.CompletedTask;

        var load = renderer.LoadAsync();
        var pause = renderer.PauseAsync();
        var resize = renderer.ResizeAsync(Size);
        await Task.Delay(50);
        Assert.Equal(["Initialize", "Load"], renderer.Calls);
        Assert.Equal(RendererState.Loading, renderer.State);

        release.SetResult();
        await Task.WhenAll(load, pause, resize).WaitAsync(Timeout);

        Assert.Equal(1, renderer.MaxConcurrency);
        Assert.Equal(["Initialize", "Load", "Pause", "Resize"], renderer.Calls);
        Assert.Equal(RendererState.Paused, renderer.State);
    }

    [Fact]
    public async Task ConcurrentInitialize_RunsOnceAndRejectsTheOther()
    {
        var release = new TaskCompletionSource();
        var renderer = new FakeRenderer { Behavior = (_, _) => release.Task };

        var first = renderer.InitializeAsync();
        var second = renderer.InitializeAsync();
        release.SetResult();

        await first.WaitAsync(Timeout);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.WaitAsync(Timeout));
        Assert.Single(renderer.Calls, "Initialize");
        Assert.Equal(RendererState.Ready, renderer.State);
    }

    // ---- Failures reported outside a lifecycle call ----

    [Theory]
    [InlineData(RendererState.Ready)]
    [InlineData(RendererState.Running)]
    [InlineData(RendererState.Paused)]
    public async Task ReportFailure_MovesActiveRendererToFailed(RendererState state)
    {
        var renderer = await InStateAsync(state);
        var error = new InvalidDataException("render process exited");

        await renderer.ReportFailure(error).WaitAsync(Timeout);

        Assert.Equal(RendererState.Failed, renderer.State);
        Assert.Same(error, renderer.LastError);
        Assert.Equal((state, RendererState.Failed), (renderer.Transitions[^1].Previous, renderer.Transitions[^1].Current));
        Assert.Same(error, renderer.Transitions[^1].Error);
        await renderer.DisposeAsync();
        Assert.Equal(RendererState.Disposed, renderer.State);
    }

    [Theory]
    [InlineData(RendererState.Created)]
    [InlineData(RendererState.Failed)]
    public async Task ReportFailure_IgnoredWhenNotActive(RendererState state)
    {
        var renderer = await InStateAsync(state);
        var before = renderer.LastError;
        var transitions = renderer.Transitions.Count;

        await renderer.ReportFailure(new InvalidDataException("late")).WaitAsync(Timeout);

        Assert.Equal(state, renderer.State);
        Assert.Same(before, renderer.LastError);
        Assert.Equal(transitions, renderer.Transitions.Count);
    }

    [Fact]
    public async Task ReportFailure_AfterDisposeDoesNothingAndDoesNotThrow()
    {
        var renderer = await StartedAsync();
        await renderer.DisposeAsync();

        await renderer.ReportFailure(new InvalidDataException("late")).WaitAsync(Timeout);

        Assert.Equal(RendererState.Disposed, renderer.State);
        Assert.Null(renderer.LastError);
    }

    [Fact]
    public async Task ReportFailure_WaitsForRunningCallThenFails()
    {
        var renderer = await StartedAsync();
        var release = new TaskCompletionSource();
        var paused = new TaskCompletionSource();
        renderer.Behavior = async (name, _) =>
        {
            if (name != "Pause") return;
            paused.TrySetResult();
            await release.Task;
        };
        var pause = renderer.PauseAsync();
        await paused.Task.WaitAsync(Timeout);

        var report = renderer.ReportFailure(new InvalidDataException("crash"));
        await Task.Delay(50);
        Assert.False(report.IsCompleted);
        Assert.Equal(RendererState.Running, renderer.State);

        release.SetResult();
        await pause.WaitAsync(Timeout);
        await report.WaitAsync(Timeout);
        Assert.Equal([RendererState.Paused, RendererState.Failed], renderer.StatesSeen[^2..]);
        await renderer.DisposeAsync();
    }

    [Fact]
    public async Task ReportFailure_WhileHookFails_KeepsHookErrorAndFailsOnce()
    {
        var renderer = new FakeRenderer();
        await renderer.InitializeAsync();
        var hookError = new InvalidDataException("load failed");
        var loading = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        renderer.Behavior = async (_, _) =>
        {
            loading.TrySetResult();
            await release.Task;
            throw hookError;
        };
        var load = renderer.LoadAsync();
        await loading.Task.WaitAsync(Timeout);

        var report = renderer.ReportFailure(new InvalidDataException("crash"));
        release.SetResult();

        await Assert.ThrowsAsync<InvalidDataException>(() => load.WaitAsync(Timeout));
        await report.WaitAsync(Timeout);
        Assert.Same(hookError, renderer.LastError);
        Assert.Single(renderer.StatesSeen, RendererState.Failed);
        await renderer.DisposeAsync();
    }

    [Fact]
    public async Task ReportFailure_PendingDuringDispose_EndsDisposedWithoutThrowing()
    {
        var renderer = await StartedAsync();
        var paused = new TaskCompletionSource();
        renderer.Behavior = async (name, token) =>
        {
            if (name != "Pause") return;
            paused.TrySetResult();
            await Task.Delay(Timeout, token);
        };
        var pause = renderer.PauseAsync();
        await paused.Task.WaitAsync(Timeout);
        var report = renderer.ReportFailure(new InvalidDataException("crash"));

        await renderer.DisposeAsync();

        await report.WaitAsync(Timeout);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pause.WaitAsync(Timeout));
        Assert.Equal(RendererState.Disposed, renderer.State);
        Assert.DoesNotContain(RendererState.Failed, renderer.StatesSeen);
    }

    [Fact]
    public async Task ReportFailure_RejectsNull()
    {
        var renderer = new FakeRenderer();
        await Assert.ThrowsAsync<ArgumentNullException>(() => renderer.ReportFailure(null!));
    }

    // ---- Helpers ----

    private static async Task<FakeRenderer> StartedAsync()
    {
        var renderer = new FakeRenderer();
        await renderer.InitializeAsync();
        await renderer.LoadAsync();
        return renderer;
    }

    private static async Task<FakeRenderer> InStateAsync(RendererState state)
    {
        var renderer = new FakeRenderer();
        switch (state)
        {
            case RendererState.Created:
                break;
            case RendererState.Ready:
                await renderer.InitializeAsync();
                break;
            case RendererState.Running:
                await renderer.InitializeAsync();
                await renderer.LoadAsync();
                break;
            case RendererState.Paused:
                await renderer.InitializeAsync();
                await renderer.LoadAsync();
                await renderer.PauseAsync();
                break;
            case RendererState.Failed:
                renderer.Behavior = (_, _) => throw new InvalidDataException("setup failure");
                await Assert.ThrowsAsync<InvalidDataException>(() => renderer.InitializeAsync());
                renderer.Behavior = null;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state));
        }

        Assert.Equal(state, renderer.State);
        return renderer;
    }

    private static Task Invoke(IWallpaperRenderer renderer, string operation, CancellationToken token = default) =>
        operation switch
        {
            "Initialize" => renderer.InitializeAsync(token),
            "Load" => renderer.LoadAsync(token),
            "Pause" => renderer.PauseAsync(token),
            "Resume" => renderer.ResumeAsync(token),
            "Resize" => renderer.ResizeAsync(Size, token),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
}
