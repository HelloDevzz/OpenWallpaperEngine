using OpenWallpaperEngine.Core.Tests;
using OpenWallpaperEngine.WallpaperHost.Web;
using Xunit;

namespace OpenWallpaperEngine.WallpaperHost.Tests;

/// <summary>Request state machine, limits and response streams, without WebView2.</summary>
public sealed class ResourceControlTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // ---- RequestSlot ----

    private sealed class RecordingSink : IDeferralSink
    {
        private readonly Lock _sync = new();
        public List<string> Calls { get; } = [];
        public bool ThrowOnSet { get; init; }

        public void SetResponse(WebResponse response)
        {
            lock (_sync) Calls.Add($"Set:{response.Status}");
            if (ThrowOnSet) throw new InvalidOperationException("WebView2 closed");
        }

        public void Complete()
        {
            lock (_sync) Calls.Add("Complete");
        }
    }

    [Fact]
    public void Slot_CompletesOnceWithResponseFirst()
    {
        var sink = new RecordingSink();
        var slot = new RequestSlot(sink);

        Assert.True(slot.TryComplete(WebResponse.Error(200, "OK")));
        Assert.False(slot.TryCancel(WebResponse.Error(504, "Gateway Timeout")));
        Assert.False(slot.TryComplete(WebResponse.Error(200, "OK")));

        Assert.Equal(["Set:200", "Complete"], sink.Calls);
        Assert.Equal(RequestState.Completed, slot.State);
    }

    [Fact]
    public void Slot_LateResultLosesToTimeout()
    {
        var sink = new RecordingSink();
        var slot = new RequestSlot(sink);

        Assert.True(slot.TryCancel(WebResponse.Error(504, "Gateway Timeout")));
        Assert.False(slot.TryComplete(WebResponse.Error(200, "OK")));

        Assert.Equal(["Set:504", "Complete"], sink.Calls);
        Assert.Equal(RequestState.Cancelled, slot.State);
    }

    [Fact]
    public void Slot_CompletesEvenWhenSettingResponseThrows()
    {
        var sink = new RecordingSink { ThrowOnSet = true };
        var slot = new RequestSlot(sink);

        Assert.True(slot.TryComplete(WebResponse.Error(200, "OK")));

        Assert.Equal(["Set:200", "Complete"], sink.Calls);
        Assert.IsType<InvalidOperationException>(slot.SinkError);
    }

    [Fact]
    public async Task Slot_RacingResultTimeoutAndDispose_FinishesExactlyOnce()
    {
        for (var i = 0; i < 10_000; i++)
        {
            var sink = new RecordingSink();
            var slot = new RequestSlot(sink);
            using var start = new ManualResetEventSlim();
            var racers = new[]
            {
                Task.Run(() => { start.Wait(); return slot.TryComplete(WebResponse.Error(200, "OK")); }),
                Task.Run(() => { start.Wait(); return slot.TryCancel(WebResponse.Error(504, "Gateway Timeout")); }),
                Task.Run(() => { start.Wait(); return slot.TryCancel(WebResponse.Error(503, "Service Unavailable")); })
            };
            start.Set();
            var wins = await Task.WhenAll(racers);

            Assert.Equal(1, wins.Count(w => w));
            Assert.Equal(2, sink.Calls.Count);
            Assert.StartsWith("Set:", sink.Calls[0]);
            Assert.Equal("Complete", sink.Calls[1]);
        }
    }

    // ---- Limits ----

    [Fact]
    public void Limits_DefaultsAreValidAndBadValuesRejected()
    {
        WebResourceLimits.Default.Validate();
        Assert.Throws<ArgumentOutOfRangeException>(() => new WebResourceLimits { MaxActivePerRenderer = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new WebResourceLimits { MaxQueuedGlobal = -1 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new WebResourceLimits { QueueTimeout = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new WebResourceLimits { MaxOpenStreamsPerRenderer = 300, MaxOpenStreamsGlobal = 256 }.Validate());
        Assert.Equal(128, WebResourceLimits.Default.MaxQueuedGlobal);
        Assert.Equal(32L * 1024 * 1024, WebResourceLimits.Default.MaxFullResponseBytes);
        Assert.Equal(2L * 1024 * 1024, WebResourceLimits.Default.MaxRangeChunkBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => new WebResourceLimits { MaxFullResponseBytes = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new WebResourceLimits { MaxRangeChunkBytes = -1 }.Validate());
        Assert.Equal(32L * 1024 * 1024, WebResourceLimits.Default.MaxFullResponseBytesPerRenderer);
        Assert.Equal(32L * 1024 * 1024, WebResourceLimits.Default.MaxFullResponseBytesGlobal);
        Assert.Equal(2L * 1024 * 1024, WebResourceLimits.Default.MaxUnbudgetedFullResponseBytes);
        // A file that may be sent whole must fit both budgets, and the renderer budget cannot exceed the global one.
        Assert.Throws<ArgumentOutOfRangeException>(() => new WebResourceLimits { MaxFullResponseBytesPerRenderer = 16L * 1024 * 1024 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new WebResourceLimits { MaxFullResponseBytesGlobal = 16L * 1024 * 1024 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new WebResourceLimits { MaxUnbudgetedFullResponseBytes = -1 }.Validate());
    }

    // ---- Full-response byte budget ----

    [Fact]
    public async Task Bytes_RendererAndGlobalBudgetsAreBothEnforced()
    {
        var global = new ResourceBudget(10, 100, 10, maxFullResponseBytes: 64);
        var rendererA = new ResourceBudget(10, 100, 10, maxFullResponseBytes: 32);
        var rendererB = new ResourceBudget(10, 100, 10, maxFullResponseBytes: 32);
        var rendererC = new ResourceBudget(10, 100, 10, maxFullResponseBytes: 32);
        var a = new ResourceLimiter(rendererA, global, TimeSpan.FromMilliseconds(100));
        var b = new ResourceLimiter(rendererB, global, TimeSpan.FromMilliseconds(100));
        var c = new ResourceLimiter(rendererC, global, TimeSpan.FromMilliseconds(100));

        Assert.Equal(AcquireStatus.Acquired, await a.ReserveBytesAsync(32, default));
        Assert.Equal(AcquireStatus.TimedOut, await a.ReserveBytesAsync(1, default));   // Renderer full, global has room.
        Assert.Equal(AcquireStatus.Acquired, await b.ReserveBytesAsync(32, default));
        Assert.Equal(AcquireStatus.TimedOut, await c.ReserveBytesAsync(1, default));   // Global full, renderer has room.
        Assert.Equal((32L, 32L, 0L, 64L), (rendererA.FullResponseBytes, rendererB.FullResponseBytes, rendererC.FullResponseBytes, global.FullResponseBytes));

        a.ReleaseBytes(32);
        b.ReleaseBytes(32);
        AssertBytesIdle(global, rendererA, rendererB, rendererC);
        Assert.Equal(64, global.PeakFullResponseBytes);
    }

    [Fact]
    public async Task Bytes_WaitingRequestIsAdmittedWhenBytesAreReturned()
    {
        var global = new ResourceBudget(10, 100, 10, 64);
        var renderer = new ResourceBudget(10, 100, 10, 32);
        var limiter = new ResourceLimiter(renderer, global, Timeout);
        Assert.Equal(AcquireStatus.Acquired, await limiter.ReserveBytesAsync(20, default));

        var waiting = limiter.ReserveBytesAsync(20, default);
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        Assert.Equal((1, 1), (renderer.Queued, global.Queued));

        limiter.ReleaseBytes(20);
        Assert.Equal(AcquireStatus.Acquired, await waiting.WaitAsync(Timeout));
        Assert.Equal((0, 0, 20L), (renderer.Queued, global.Queued, renderer.FullResponseBytes));
        limiter.ReleaseBytes(20);
        AssertBytesIdle(global, renderer);
    }

    [Fact]
    public async Task Bytes_QueueTimeoutReturnsTimedOutAndReleasesTheQueueEntry()
    {
        var global = new ResourceBudget(10, 100, 10, 64);
        var renderer = new ResourceBudget(10, 100, 10, 32);
        var limiter = new ResourceLimiter(renderer, global, TimeSpan.FromMilliseconds(200));
        Assert.Equal(AcquireStatus.Acquired, await limiter.ReserveBytesAsync(32, default));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(AcquireStatus.TimedOut, await limiter.ReserveBytesAsync(32, default).WaitAsync(Timeout));
        Assert.InRange(watch.ElapsedMilliseconds, 150, 5000);
        Assert.Empty(global.ByteWaiters);
        Assert.Equal(1, renderer.QueueTimeouts);

        limiter.ReleaseBytes(32);
        AssertBytesIdle(global, renderer);
    }

    [Fact]
    public async Task Bytes_CancellationWhileWaitingReleasesEverything()
    {
        var global = new ResourceBudget(10, 100, 10, 64);
        var renderer = new ResourceBudget(10, 100, 10, 32);
        var limiter = new ResourceLimiter(renderer, global, Timeout);
        Assert.Equal(AcquireStatus.Acquired, await limiter.ReserveBytesAsync(32, default));
        using var cancel = new CancellationTokenSource();

        var waiting = limiter.ReserveBytesAsync(32, cancel.Token);
        await Task.Delay(50);
        await cancel.CancelAsync();

        Assert.Equal(AcquireStatus.Cancelled, await waiting.WaitAsync(Timeout));
        Assert.Empty(global.ByteWaiters);
        limiter.ReleaseBytes(32);
        AssertBytesIdle(global, renderer);
    }

    [Fact]
    public async Task Bytes_FullQueueIsRefusedAtOnce()
    {
        var global = new ResourceBudget(10, 100, 10, 64);
        var renderer = new ResourceBudget(10, maxQueued: 1, 10, maxFullResponseBytes: 32);
        var limiter = new ResourceLimiter(renderer, global, Timeout);
        Assert.Equal(AcquireStatus.Acquired, await limiter.ReserveBytesAsync(32, default));
        var waiting = limiter.ReserveBytesAsync(32, default);

        Assert.Equal(AcquireStatus.QueueFull, await limiter.ReserveBytesAsync(32, default).WaitAsync(TimeSpan.FromSeconds(1)));

        limiter.ReleaseBytes(32);
        Assert.Equal(AcquireStatus.Acquired, await waiting.WaitAsync(Timeout));
        limiter.ReleaseBytes(32);
        AssertBytesIdle(global, renderer);
    }

    [Fact]
    public async Task Bytes_ManyConcurrentRequestsNeverOvercommitAndAllBytesReturn()
    {
        const long perRenderer = 32, globalMax = 64;
        var global = new ResourceBudget(100, 10_000, 100, globalMax);
        var renderers = Enumerable.Range(0, 4).Select(_ => new ResourceBudget(100, 10_000, 100, perRenderer)).ToArray();
        // Short timeouts make grants race with timeouts; a long one lets most requests through.
        var limiters = renderers.SelectMany(r => new[]
        {
            new ResourceLimiter(r, global, TimeSpan.FromMilliseconds(5)),
            new ResourceLimiter(r, global, Timeout)
        }).ToArray();
        var statuses = new System.Collections.Concurrent.ConcurrentBag<AcquireStatus>();
        using var start = new ManualResetEventSlim();

        var work = Enumerable.Range(0, 2000).Select(i => Task.Run(async () =>
        {
            var limiter = limiters[i % limiters.Length];
            var bytes = 1 + i % 32;
            start.Wait();
            var status = await limiter.ReserveBytesAsync(bytes, default);
            statuses.Add(status);
            if (status != AcquireStatus.Acquired)
                return;
            Assert.InRange(global.FullResponseBytes, bytes, globalMax);
            await Task.Yield();
            limiter.ReleaseBytes(bytes);
        })).ToArray();
        start.Set();
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Contains(AcquireStatus.Acquired, statuses);
        Assert.InRange(global.PeakFullResponseBytes, 1, globalMax);
        Assert.All(renderers, r => Assert.InRange(r.PeakFullResponseBytes, 1, perRenderer));
        Assert.Empty(global.ByteWaiters);
        AssertBytesIdle([global, .. renderers]);
    }

    private static void AssertBytesIdle(params ResourceBudget[] budgets)
    {
        foreach (var budget in budgets)
        {
            Assert.Equal(0, budget.FullResponseBytes);
            Assert.Equal(0, budget.Queued);
        }
    }

    [Fact]
    public async Task Limiter_RefusesAtOnceWhenRendererQueueIsFull()
    {
        var renderer = new ResourceBudget(maxActive: 1, maxQueued: 2, maxStreams: 1);
        var global = new ResourceBudget(10, 100, 10);
        var limiter = new ResourceLimiter(renderer, global, Timeout);

        Assert.Equal(AcquireStatus.Acquired, await limiter.AcquireAsync(default));
        var waiting1 = limiter.AcquireAsync(default);
        var waiting2 = limiter.AcquireAsync(default);
        Assert.Equal(AcquireStatus.QueueFull, await limiter.AcquireAsync(default).WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(2, renderer.Queued);
        Assert.Equal(2, global.Queued);

        limiter.Release();
        Assert.Equal(AcquireStatus.Acquired, await waiting1.WaitAsync(Timeout));
        limiter.Release();
        Assert.Equal(AcquireStatus.Acquired, await waiting2.WaitAsync(Timeout));
        limiter.Release();
        AssertIdle(renderer, global);
    }

    [Fact]
    public async Task Limiter_RefusesAtOnceWhenGlobalQueueIsFull()
    {
        var global = new ResourceBudget(maxActive: 1, maxQueued: 2, maxStreams: 10);
        var a = new ResourceLimiter(new ResourceBudget(5, 5, 5), global, Timeout);
        var b = new ResourceLimiter(new ResourceBudget(5, 5, 5), global, Timeout);

        Assert.Equal(AcquireStatus.Acquired, await a.AcquireAsync(default));
        var queuedA = a.AcquireAsync(default);
        var queuedB = b.AcquireAsync(default);

        Assert.Equal(AcquireStatus.QueueFull, await b.AcquireAsync(default).WaitAsync(TimeSpan.FromSeconds(1)));

        a.Release();
        var first = await Task.WhenAny(queuedA, queuedB).WaitAsync(Timeout);
        Assert.Equal(AcquireStatus.Acquired, await first);
        (first == queuedA ? a : b).Release();
        var second = first == queuedA ? queuedB : queuedA;
        Assert.Equal(AcquireStatus.Acquired, await second.WaitAsync(Timeout));
        (second == queuedA ? a : b).Release();
        Assert.Equal(0, global.Queued);
        Assert.Equal(0, global.ActiveCount);
    }

    [Fact]
    public async Task Limiter_TimesOutAndCancelsWithoutLeakingCounters()
    {
        var renderer = new ResourceBudget(1, 10, 1);
        var global = new ResourceBudget(1, 10, 1);
        var limiter = new ResourceLimiter(renderer, global, TimeSpan.FromMilliseconds(100));
        Assert.Equal(AcquireStatus.Acquired, await limiter.AcquireAsync(default));

        Assert.Equal(AcquireStatus.TimedOut, await limiter.AcquireAsync(default).WaitAsync(Timeout));

        using var cancel = new CancellationTokenSource();
        var limiterLong = new ResourceLimiter(renderer, global, Timeout);
        var waiting = limiterLong.AcquireAsync(cancel.Token);
        await cancel.CancelAsync();
        Assert.Equal(AcquireStatus.Cancelled, await waiting.WaitAsync(Timeout));

        limiter.Release();
        AssertIdle(renderer, global);
    }

    [Fact]
    public async Task Limiter_GlobalSlotTimeoutReturnsRendererSlot()
    {
        var renderer = new ResourceBudget(2, 10, 1);
        var global = new ResourceBudget(1, 10, 1);
        var other = new ResourceLimiter(new ResourceBudget(1, 10, 1), global, Timeout);
        var limiter = new ResourceLimiter(renderer, global, TimeSpan.FromMilliseconds(100));
        Assert.Equal(AcquireStatus.Acquired, await other.AcquireAsync(default));

        Assert.Equal(AcquireStatus.TimedOut, await limiter.AcquireAsync(default).WaitAsync(Timeout));

        Assert.Equal(0, renderer.ActiveCount);
        other.Release();
        AssertIdle(renderer, global);
    }

    [Fact]
    public async Task Limiter_ManyRenderersNeverExceedGlobalActiveLimit()
    {
        var limits = new WebResourceLimits { MaxActivePerRenderer = 4, MaxActiveGlobal = 6, MaxQueuedPerRenderer = 100, MaxQueuedGlobal = 300 };
        var global = ResourceBudget.Global(limits);
        var renderers = Enumerable.Range(0, 3).Select(_ => ResourceBudget.ForRenderer(limits)).ToArray();
        var limiters = renderers.Select(r => new ResourceLimiter(r, global, Timeout)).ToArray();
        var peakGlobal = 0;
        var peakRenderer = 0;
        var sync = new Lock();

        var work = Enumerable.Range(0, 3 * 60).Select(i => Task.Run(async () =>
        {
            var limiter = limiters[i % 3];
            Assert.Equal(AcquireStatus.Acquired, await limiter.AcquireAsync(default));
            lock (sync)
            {
                peakGlobal = Math.Max(peakGlobal, global.ActiveCount);
                peakRenderer = Math.Max(peakRenderer, renderers.Max(r => r.ActiveCount));
            }
            await Task.Delay(2);
            limiter.Release();
        }));
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.InRange(peakGlobal, 1, 6);
        Assert.InRange(peakRenderer, 1, 4);
        AssertIdle(global);
        foreach (var renderer in renderers)
            AssertIdle(renderer);
    }

    [Fact]
    public void Limiter_StreamSlotsRollBackWhenGlobalIsFull()
    {
        var global = new ResourceBudget(1, 1, maxStreams: 1);
        var a = new ResourceLimiter(new ResourceBudget(1, 1, 2), global, Timeout);
        var bRenderer = new ResourceBudget(1, 1, 2);
        var b = new ResourceLimiter(bRenderer, global, Timeout);

        Assert.True(a.TryAddStream());
        Assert.False(b.TryAddStream());
        Assert.Equal(0, bRenderer.OpenStreams);

        a.RemoveStream();
        Assert.True(b.TryAddStream());
        b.RemoveStream();
        Assert.Equal(0, global.OpenStreams);
    }

    private static void AssertIdle(params ResourceBudget[] budgets)
    {
        foreach (var budget in budgets)
        {
            Assert.Equal(0, budget.Queued);
            Assert.Equal(0, budget.ActiveCount);
        }
    }

    // ---- ResponseStream ----

    [Fact]
    public void Stream_ReadsOnlyItsRangeAndSeeks()
    {
        using var temp = new TemporaryDirectory();
        var path = WriteBytes(temp, 100);
        var stream = new ResponseStream(OpenRead(path), 10, 20);

        var buffer = new byte[64];
        Assert.Equal(20, stream.Length);
        Assert.Equal(5, stream.Read(buffer, 0, 5));
        Assert.Equal(Enumerable.Range(10, 5).Select(i => (byte)i), buffer.Take(5));
        Assert.Throws<IOException>(() => stream.Seek(21, SeekOrigin.Begin));

        stream.Seek(2, SeekOrigin.Begin);
        Assert.Equal(18, ReadAll(stream, buffer));
        Assert.Equal(Enumerable.Range(12, 18).Select(i => (byte)i), buffer.Take(18));
        stream.Dispose();
    }

    [Fact]
    public void Stream_ReadingTheWholeBodyClosesTheFileOnce()
    {
        // WebView2 may keep a finished stream alive; the file and the stream slot must not wait for it.
        using var temp = new TemporaryDirectory();
        var path = WriteBytes(temp, 100);
        var closed = 0;
        var stream = new ResponseStream(OpenRead(path), 90, 10, _ => Interlocked.Increment(ref closed));

        Assert.Equal(6, stream.Read(new byte[6]));
        Assert.False(stream.IsClosed);
        Assert.Equal(4, stream.Read(new byte[64]));

        Assert.True(stream.IsClosed);
        Assert.Equal(1, closed);
        Assert.Equal(0, stream.Read(new byte[4]));
        File.Delete(path); // Fails if the handle were still open.
        stream.Dispose();
        Assert.Equal(1, closed);
    }

    [Fact]
    public void Stream_CloseWithoutReadsReleasesFileOnceAndThenReadsEnd()
    {
        using var temp = new TemporaryDirectory();
        var path = WriteBytes(temp, 10);
        var closed = 0;
        var stream = new ResponseStream(OpenRead(path), 0, 10, _ => Interlocked.Increment(ref closed));

        stream.RequestClose();
        stream.RequestClose();
        stream.Dispose();

        Assert.True(stream.IsClosed);
        Assert.Equal(1, closed);
        Assert.Equal(0, stream.Read(new byte[4]));
        File.Delete(path); // Fails if the handle were still open (opened without FileShare.Delete).
    }

    [Fact]
    public async Task Stream_CloseDuringReadsNeverDisposesUnderAReader()
    {
        using var temp = new TemporaryDirectory();
        var path = WriteBytes(temp, 1 << 20);

        for (var i = 0; i < 300; i++)
        {
            var closed = 0;
            var stream = new ResponseStream(OpenRead(path), 0, 1 << 20, _ => Interlocked.Increment(ref closed));
            var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
            {
                var buffer = new byte[256];
                while (stream.Read(buffer) > 0)
                {
                }
            })).ToArray();
            await Task.Delay(1);
            stream.RequestClose();

            // Any ObjectDisposedException from a read under a close would fault a reader.
            await Task.WhenAll(readers).WaitAsync(Timeout);
            Assert.True(stream.IsClosed);
            Assert.Equal(1, closed);
        }

        File.Delete(path);
    }

    private static string WriteBytes(TemporaryDirectory temp, int length)
    {
        var path = Path.Combine(temp.Path, $"data-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, Enumerable.Range(0, length).Select(i => (byte)i).ToArray());
        return path;
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);

    private static int ReadAll(Stream stream, byte[] buffer)
    {
        int total = 0, read;
        while ((read = stream.Read(buffer, total, buffer.Length - total)) > 0)
            total += read;
        return total;
    }
}
