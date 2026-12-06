using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using OpenWallpaperEngine.Core.Rendering;
using OpenWallpaperEngine.Platform.Windows.Windowing;
using OpenWallpaperEngine.WallpaperHost.Tests.Support;
using OpenWallpaperEngine.WallpaperHost.Web;
using Xunit;
using Xunit.Abstractions;

namespace OpenWallpaperEngine.WallpaperHost.Tests;

/// <summary>WebRenderer against the real WebView2 Runtime. Each test gets its own user data folder and STA host.</summary>
[Collection(WebView2Collection.Name)]
public sealed partial class WebRendererIntegrationTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private const string BasicPage = "<!doctype html><title>ok</title><body>wallpaper</body>";
    private const long Mib = 1024 * 1024;
    private const string SlowImagePage = "<!doctype html><title>slow</title><img src=\"slow.png\">";

    private sealed class Harness : IAsyncDisposable
    {
        public required TestPackage Package { get; init; }
        public required StaHost Host { get; init; }
        public required WebViewEnvironmentProvider Provider { get; init; }
        public required WebRenderer Renderer { get; init; }
        public UnobservedExceptions Unobserved { get; } = new();
        public List<RendererState> States { get; } = [];

        public static async Task<Harness> CreateAsync(TestPackage package, WebResourceLimits? limits = null)
        {
            var host = await StaHost.StartAsync();
            var provider = new WebViewEnvironmentProvider(package.UserDataFolder, limits);
            var renderer = new WebRenderer(package.CreateContext(), host.Surface, provider);
            var harness = new Harness { Package = package, Host = host, Provider = provider, Renderer = renderer };
            renderer.StateChanged += (_, e) => { lock (harness.States) harness.States.Add(e.Current); };
            return harness;
        }

        public Task<System.Text.Json.JsonElement> EvalAsync(string body, TimeSpan? timeout = null) =>
            Host.RunAsync(() => PageScript.EvalAsync(Renderer.CoreWebView!, body, timeout));

        public Task<int[]> RendererProcessIdsAsync() => Host.Run(() => Provider.CurrentEnvironment!.GetProcessInfos()
            .Where(p => p.Kind == CoreWebView2ProcessKind.Renderer).Select(p => p.ProcessId).ToArray());

        /// <summary>Disposes and checks the cleanup guarantees every test relies on.</summary>
        public async Task DisposeAndVerifyAsync()
        {
            await Renderer.DisposeAsync().AsTask().WaitAsync(Timeout);
            Assert.Equal(RendererState.Disposed, Renderer.State);
            Assert.Equal(0, Provider.PendingCreations);
            Assert.True(await Provider.WaitForBrowserExitAsync(TimeSpan.FromSeconds(30)), "Browser process did not exit.");
            Assert.Empty(Host.DispatcherErrors);
            Assert.Empty(Unobserved.Collect());
        }

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeAsync();
            await Host.DisposeAsync();
            Unobserved.Dispose();
            Package.Dispose();
        }
    }

    [WebView2Fact]
    public async Task FullLifecycle_ServesPackageOnItsOwnOriginAndCleansUp()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage));

        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        Assert.Equal(RendererState.Ready, h.Renderer.State);
        Assert.Equal(1, h.Provider.PendingCreations);

        await h.Renderer.LoadAsync().WaitAsync(Timeout);
        Assert.Equal(RendererState.Running, h.Renderer.State);
        var page = await h.EvalAsync("return document.title + '|' + location.origin + '|' + location.protocol;");
        Assert.Equal($"ok|https://{h.Renderer.Origin.Host}|https:", page.GetString());

        await h.Renderer.PauseAsync().WaitAsync(Timeout);
        Assert.Equal(RendererState.Paused, h.Renderer.State);
        await h.Renderer.ResumeAsync().WaitAsync(Timeout);
        await h.Renderer.ResizeAsync(new RenderSize(640, 480, 1.25)).WaitAsync(Timeout);
        Assert.Equal(RendererState.Running, h.Renderer.State);

        await h.DisposeAndVerifyAsync();
        Assert.True(await h.Host.Run(() => NativeWindow.IsAlive(h.Host.Handle)), "The renderer destroyed the host window.");
    }

    [WebView2Fact]
    public async Task Load_MissingEntryFileFails()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage));
        File.Delete(Path.Combine(h.Package.Folder, "index.html"));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);

        await Assert.ThrowsAsync<WebRendererException>(() => h.Renderer.LoadAsync().WaitAsync(Timeout));

        Assert.Equal(RendererState.Failed, h.Renderer.State);
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task Baseline_OtherOriginsAreInterceptedAndRefused_NavigationAndPopupsBlocked()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage, ("secret-in-package.txt", "s"u8.ToArray())));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        var result = await h.EvalAsync("""
            const violations = [];
            document.addEventListener('securitypolicyviolation', e => violations.push(e.effectiveDirective + ' ' + e.blockedURI));
            const img = new Promise(r => { const i = new Image(); i.onload = () => r('loaded'); i.onerror = () => r('error'); i.src = 'https://example.com/x.png'; });
            await fetch('https://example.com/a', { mode: 'no-cors' }).catch(() => {});
            const popup = window.open('https://example.com/');
            location.href = 'https://example.com/';
            await new Promise(r => setTimeout(r, 1500));
            const own = await fetch('secret-in-package.txt').then(r => r.status);
            const missing = await fetch('nope.txt').then(r => r.status);
            const traversal = await fetch('/%2e%2e/secret.txt').then(r => r.status);
            return { img: await img, popupBlocked: popup === null, origin: location.origin, own, missing, traversal, violations };
            """);

        output.WriteLine(result.ToString());
        Assert.Equal("error", result.GetProperty("img").GetString());
        Assert.True(result.GetProperty("popupBlocked").GetBoolean());
        Assert.Equal($"https://{h.Renderer.Origin.Host}", result.GetProperty("origin").GetString());
        Assert.Equal(200, result.GetProperty("own").GetInt32());
        Assert.Equal(404, result.GetProperty("missing").GetInt32());
        Assert.Equal(404, result.GetProperty("traversal").GetInt32());
        // Since M3.2 the CSP stops these requests in the page, before they reach the handler's 403. Evidence that
        // they were blocked, not that every network path is closed (see docs/KNOWN-ISSUES.md).
        var violations = result.GetProperty("violations").EnumerateArray().Select(v => v.GetString()!).ToArray();
        Assert.Contains("img-src https://example.com/x.png", violations);
        Assert.Contains("connect-src https://example.com/a", violations);
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task Range_PartialSuffixUnsatisfiableAndFull()
    {
        var data = Enumerable.Range(0, 256_000).Select(i => (byte)i).ToArray();
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage, ("data.bin", data)));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        var r = await h.EvalAsync("""
            const a = await fetch('data.bin', { headers: { Range: 'bytes=10-19' } });
            const ab = Array.from(new Uint8Array(await a.arrayBuffer()));
            const b = await fetch('data.bin', { headers: { Range: 'bytes=-5' } });
            const bb = Array.from(new Uint8Array(await b.arrayBuffer()));
            const c = await fetch('data.bin', { headers: { Range: 'bytes=999999-' } });
            const d = await fetch('data.bin');
            const dl = (await d.arrayBuffer()).byteLength;
            return { aS: a.status, aR: a.headers.get('content-range'), ab, bS: b.status, bb, cS: c.status,
                     cR: c.headers.get('content-range'), dS: d.status, dl, type: d.headers.get('content-type'),
                     nosniff: d.headers.get('x-content-type-options'), ranges: d.headers.get('accept-ranges') };
            """);

        output.WriteLine(r.ToString());
        Assert.Equal(206, r.GetProperty("aS").GetInt32());
        Assert.Equal("bytes 10-19/256000", r.GetProperty("aR").GetString());
        Assert.Equal(Enumerable.Range(10, 10), r.GetProperty("ab").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Equal(206, r.GetProperty("bS").GetInt32());
        Assert.Equal(data[^5..].Select(b => (int)b), r.GetProperty("bb").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Equal(416, r.GetProperty("cS").GetInt32());
        Assert.Equal("bytes */256000", r.GetProperty("cR").GetString());
        Assert.Equal(200, r.GetProperty("dS").GetInt32());
        Assert.Equal(256_000, r.GetProperty("dl").GetInt32());
        Assert.Equal("application/octet-stream", r.GetProperty("type").GetString());
        Assert.Equal("nosniff", r.GetProperty("nosniff").GetString());
        Assert.Equal("bytes", r.GetProperty("ranges").GetString());
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task LargeFile_WholeRequestGets413AndRangeChunksStreamWithBoundedMemoryAndResponsiveUi()
    {
        const long size = 512 * Mib;
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage));
        h.Package.CreateSparseFile("big.bin", size);
        h.Package.CreateSparseFile("limit.bin", 32 * Mib);
        h.Package.CreateSparseFile("over.bin", 32 * Mib + 1);
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);
        var log = new ResponseLog();
        log.Attach(h.Renderer.Server!);
        await using var monitor = HostMonitor.Start(h.Host);

        var r = await h.EvalAsync("""
            const whole = await fetch('big.bin');
            const wholeBody = (await whole.arrayBuffer()).byteLength;
            const over = await fetch('over.bin');
            const limit = await fetch('limit.bin');
            const limitBody = (await limit.arrayBuffer()).byteLength;
            const first = await fetch('big.bin', { headers: { Range: 'bytes=0-' } });
            const firstBody = (await first.arrayBuffer()).byteLength;
            // Read the whole file the way a media element does: ask for the rest, take what comes, repeat.
            let pos = 0, requests = 0, maxBody = 0, total = 0;
            for (;;) {
              const res = await fetch('big.bin', { headers: { Range: `bytes=${pos}-` } });
              if (res.status !== 206) throw new Error('status ' + res.status + ' at ' + pos);
              const [, from, to, all] = /bytes (\d+)-(\d+)\/(\d+)/.exec(res.headers.get('content-range')).map(Number);
              const n = (await res.arrayBuffer()).byteLength;
              if (from !== pos || n !== to - from + 1) throw new Error('bad chunk ' + from + '-' + to + ' got ' + n);
              requests++; total += n; maxBody = Math.max(maxBody, n); pos = to + 1;
              if (pos >= all) break;
            }
            return { wholeS: whole.status, wholeBody, wholeRanges: whole.headers.get('accept-ranges'),
                     overS: over.status, limitS: limit.status, limitBody,
                     firstS: first.status, firstR: first.headers.get('content-range'), firstBody,
                     requests, maxBody, total };
            """, TimeSpan.FromMinutes(5));
        await monitor.StopAsync();

        output.WriteLine(r.ToString());
        output.WriteLine(monitor.Describe("512 MiB in Range chunks"));
        Assert.Equal(413, r.GetProperty("wholeS").GetInt32());
        Assert.Equal(0, r.GetProperty("wholeBody").GetInt32());
        Assert.Equal("bytes", r.GetProperty("wholeRanges").GetString());
        Assert.Equal(413, r.GetProperty("overS").GetInt32());
        Assert.Equal(200, r.GetProperty("limitS").GetInt32());
        Assert.Equal(32 * Mib, r.GetProperty("limitBody").GetInt64());
        Assert.Equal(206, r.GetProperty("firstS").GetInt32());
        Assert.Equal($"bytes 0-{2 * Mib - 1}/{size}", r.GetProperty("firstR").GetString());
        Assert.Equal(2 * Mib, r.GetProperty("firstBody").GetInt64());
        Assert.Equal(size, r.GetProperty("total").GetInt64());
        Assert.Equal(size / (2 * Mib), r.GetProperty("requests").GetInt64());
        Assert.Equal(2 * Mib, r.GetProperty("maxBody").GetInt64());
        // The server never handed WebView2 a stream for a refused request, nor one over the limits.
        Assert.All(log.For("big.bin").Where(e => e.Status == 413), e => Assert.Null(e.BodyLength));
        Assert.All(log.For("big.bin").Where(e => e.Status == 206), e => Assert.True(e.BodyLength <= 2 * Mib));
        Assert.True(monitor.PeakGrowthMb < 128, monitor.Describe("memory"));
        Assert.True(monitor.WorstUiLatency < TimeSpan.FromSeconds(1), monitor.Describe("UI"));
        await AssertServerIdleAsync(h);
        await h.DisposeAndVerifyAsync();
        output.WriteLine($"private after dispose={HostMonitor.Mb(HostMonitor.PrivateBytes()):F1} MB");
    }

    [WebView2Fact]
    public async Task Video_PlaysAndSeeksForwardAndBackThroughTwoMiBRangeChunks()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);
        var movie = await WriteTestMovieAsync(h, Path.Combine(h.Package.Folder, "movie.webm"), minimumBytes: 256 * Mib);
        var size = new FileInfo(movie).Length;
        var log = new ResponseLog();
        log.Attach(h.Renderer.Server!);
        await using var monitor = HostMonitor.Start(h.Host);

        var r = await h.EvalAsync("""
            const v = document.createElement('video');
            v.muted = true;
            v.preload = 'auto';
            document.body.appendChild(v);
            const failed = () => new Error('media error ' + (v.error && v.error.code) + ' ' + (v.error && v.error.message));
            const once = ev => new Promise((ok, no) => {
              v.addEventListener(ev, ok, { once: true });
              v.addEventListener('error', () => no(failed()), { once: true });
            });
            const within = (p, ms, what) => Promise.race([p, new Promise((_, no) => setTimeout(
              () => no(new Error(`timeout ${what} t=${v.currentTime} ready=${v.readyState} net=${v.networkState}`)), ms))]);
            const sleep = ms => new Promise(ok => setTimeout(ok, ms));
            const advance = async what => {
              const from = v.currentTime, end = Date.now() + 20000;
              while (v.currentTime < from + 0.5) {
                if (v.error) throw failed();
                if (Date.now() > end) throw new Error(`no playback ${what} t=${v.currentTime} paused=${v.paused} ready=${v.readyState}`);
                await sleep(50);
              }
              return v.currentTime;
            };
            const seek = async to => {
              const done = once('seeked');
              const started = performance.now();
              v.currentTime = to;
              await within(done, 20000, 'seek ' + to);
              const landed = v.currentTime, ms = performance.now() - started;
              return { to, landed, ms, playedTo: await advance('after seek ' + to) };
            };
            v.src = 'movie.webm';
            await within(once('loadedmetadata'), 20000, 'metadata');
            await v.play();
            const start = await advance('from start');
            const forward = await seek(v.duration * 0.8);      // Far ahead of anything buffered.
            const backUnbuffered = await seek(v.duration * 0.3); // Backwards into data never fetched.
            const backBuffered = await seek(v.duration * 0.02);  // Backwards into the start, likely still cached.
            const forwardAgain = await seek(v.duration * 0.55);
            v.pause();
            return { duration: v.duration, width: v.videoWidth, height: v.videoHeight, start, forward, backUnbuffered,
                     backBuffered, forwardAgain,
                     decoded: v.getVideoPlaybackQuality ? v.getVideoPlaybackQuality().totalVideoFrames : -1 };
            """, TimeSpan.FromMinutes(3));
        await monitor.StopAsync();

        var entries = log.For("movie.webm");
        var starts = entries.Select(ResponseLog.StartOf).ToArray();
        output.WriteLine(r.ToString());
        output.WriteLine($"movie={size} bytes, responses={entries.Length}, statuses={string.Join(',', entries.Select(e => e.Status).Distinct())}, " +
                         $"largest body={entries.Max(e => e.BodyLength ?? 0)}, starts(MiB)={string.Join(' ', starts.Select(s => s / Mib))}");
        output.WriteLine(monitor.Describe("video"));

        var duration = r.GetProperty("duration").GetDouble();
        Assert.InRange(r.GetProperty("width").GetInt32(), 1, 10_000);
        foreach (var (name, fraction) in new[] { ("forward", 0.8), ("backUnbuffered", 0.3), ("backBuffered", 0.02), ("forwardAgain", 0.55) })
        {
            var seek = r.GetProperty(name);
            Assert.InRange(seek.GetProperty("landed").GetDouble(), duration * fraction - 1, duration * fraction + 1);
            Assert.True(seek.GetProperty("playedTo").GetDouble() > seek.GetProperty("landed").GetDouble(), name + " did not play on");
        }

        // Every media response was a Range chunk of at most 2 MiB; nothing was sent whole.
        Assert.NotEmpty(entries);
        Assert.All(entries, e => Assert.Equal(206, e.Status));
        Assert.All(entries, e => Assert.InRange(e.BodyLength ?? -1, 1, 2 * Mib));
        // The forward seek fetched near 80%, and after it the backward seek fetched near 30% (not from cache).
        var forwardAt = Array.FindIndex(starts, s => s >= size * 0.7);
        Assert.True(forwardAt >= 0, "no Range request for the forward seek");
        Assert.Contains(starts.Skip(forwardAt + 1), s => s >= size * 0.25 && s <= size * 0.35);
        Assert.True(entries.Length > 3, "expected repeated Range requests");
        Assert.True(monitor.PeakGrowthMb < 128, monitor.Describe("memory"));
        Assert.True(monitor.WorstUiLatency < TimeSpan.FromSeconds(1), monitor.Describe("UI"));

        await h.DisposeAndVerifyAsync();
        await AssertServerIdleAsync(h);
        output.WriteLine($"private after dispose={HostMonitor.Mb(HostMonitor.PrivateBytes()):F1} MB");
        await DeleteEventuallyAsync(movie); // No file handle left open.
    }

    [WebView2Fact]
    public async Task ConcurrentRangeChunks_ReturnTheRightBytesAndReleaseEveryStream()
    {
        const int fileSize = 48 * 1024 * 1024;
        var data = new byte[fileSize];
        for (var i = 0; i < data.Length; i++)
            data[i] = (byte)(i % 251);
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage, ("pattern.bin", data)));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);
        var log = new ResponseLog();
        log.Attach(h.Renderer.Server!);

        var r = await h.EvalAsync("""
            const check = async start => {
              const res = await fetch('pattern.bin', { headers: { Range: `bytes=${start}-` } });
              const bytes = new Uint8Array(await res.arrayBuffer());
              const from = Number(/bytes (\d+)-/.exec(res.headers.get('content-range'))[1]);
              for (let i = 0; i < bytes.length; i++)
                if (bytes[i] !== (from + i) % 251) return { status: res.status, bad: from + i };
              return { status: res.status, from, length: bytes.length };
            };
            const ranged = Array.from({ length: 40 }, (_, k) => check(k * 1234567));
            const whole = Array.from({ length: 5 }, () => fetch('pattern.bin').then(res => res.status));
            return { ranged: await Promise.all(ranged), whole: await Promise.all(whole) };
            """, TimeSpan.FromMinutes(2));

        foreach (var (item, k) in r.GetProperty("ranged").EnumerateArray().Select((e, k) => (e, k)))
        {
            Assert.Equal(206, item.GetProperty("status").GetInt32());
            Assert.False(item.TryGetProperty("bad", out var bad), $"wrong byte at {bad}");
            Assert.Equal(k * 1234567L, item.GetProperty("from").GetInt64());
            Assert.Equal(Math.Min(2 * Mib, fileSize - k * 1234567L), item.GetProperty("length").GetInt64());
        }

        Assert.All(r.GetProperty("whole").EnumerateArray(), e => Assert.Equal(413, e.GetInt32()));
        Assert.Equal(45, log.For("pattern.bin").Length);
        await AssertServerIdleAsync(h);
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task ConcurrentFullResponses_OneRenderer_AllServedWithBoundedMemory()
    {
        var run = await RunConcurrentFullResponsesAsync(renderers: 1, filesPerRenderer: 12);

        Assert.All(run.Statuses, s => Assert.Equal(200, s));
        AssertWithinBudgets(run, WebResourceLimits.Default);
        // M3.1 regression bounds (approved): +256 MiB private bytes, 1 s UI dispatcher latency.
        Assert.True(run.Monitor.PeakGrowthMb < 256, run.Monitor.Describe("memory"));
        Assert.True(run.Monitor.WorstUiLatency < TimeSpan.FromSeconds(1), run.Monitor.Describe("UI"));
    }

    [WebView2Fact]
    public async Task ConcurrentFullResponses_ThreeRenderers_AllServedWithBoundedMemory()
    {
        var run = await RunConcurrentFullResponsesAsync(renderers: 3, filesPerRenderer: 6);

        Assert.All(run.Statuses, s => Assert.Equal(200, s));
        AssertWithinBudgets(run, WebResourceLimits.Default);
        // M3.1 regression bounds (approved): +256 MiB private bytes, 1 s UI dispatcher latency.
        Assert.True(run.Monitor.PeakGrowthMb < 256, run.Monitor.Describe("memory"));
        Assert.True(run.Monitor.WorstUiLatency < TimeSpan.FromSeconds(1), run.Monitor.Describe("UI"));
    }

    [WebView2Fact]
    public async Task ConcurrentFullResponses_OverStreamLimits_RefusedWith503AndEverythingReleased()
    {
        // Isolates the stream-count limiter from the byte budget. With the budget on, only one 32 MiB body per
        // renderer is admitted and the stream limit is never reached, so this test alone sets the unbudgeted size
        // to 32 MiB. The default configuration is not changed: DefaultConfiguration_BudgetsLargeWholeFiles checks it.
        var limits = new WebResourceLimits { MaxOpenStreamsPerRenderer = 2, MaxOpenStreamsGlobal = 3, MaxUnbudgetedFullResponseBytes = 32 * Mib };

        var run = await RunConcurrentFullResponsesAsync(renderers: 2, filesPerRenderer: 6, limits);

        Assert.All(run.Statuses, s => Assert.Contains(s, new[] { 200, 503 }));
        Assert.Contains(503, run.Statuses);
        Assert.Contains(200, run.Statuses);
        Assert.InRange(run.MaxRendererStreams, 1, 2);
        Assert.InRange(run.MaxGlobalStreams, 1, 3);
        Assert.Equal((0L, 0L), (run.PeakRendererBytes, run.PeakGlobalBytes));
    }

    /// <summary>
    /// Stress test, opt-in: the old 64 MiB global budget, which stalled the UI thread for over 1 s in some rounds of
    /// the M3.1 benchmark. Kept to compare runtime updates; run with OPENWALLPAPERENGINE_STRESS_TESTS=1.
    /// </summary>
    [WebView2StressFact]
    public Task GlobalBudgetStress_ThreeRenderersBySix_Experimental64MiB() => GlobalBudgetBenchmark_ThreeRenderersBySix(64);

    /// <summary>
    /// Global budget benchmark: 3 renderers × 6 × 32 MiB with the global full-response budget set to 32 MiB (the
    /// default since the M3.1 benchmark) or an experimental 48 MiB. Every other limit is the default.
    /// </summary>
    [WebView2Theory]
    [InlineData(48)]
    [InlineData(32)]
    public async Task GlobalBudgetBenchmark_ThreeRenderersBySix(int globalMib)
    {
        var limits = new WebResourceLimits { MaxFullResponseBytesGlobal = globalMib * Mib };
        output.WriteLine(limits == WebResourceLimits.Default
            ? "configuration: default (global 32 MiB, per renderer 32 MiB, unbudgeted <= 2 MiB, queue timeout 5 s)"
            : $"configuration: EXPERIMENTAL global {globalMib} MiB (other limits default)");

        var run = await RunConcurrentFullResponsesAsync(renderers: 3, filesPerRenderer: 6, limits);

        Assert.All(run.Statuses, s => Assert.Contains(s, new[] { 200, 503 }));
        AssertWithinBudgets(run, limits);
        Assert.True(run.Monitor.PeakGrowthMb < 256, run.Monitor.Describe("memory"));
        Assert.True(run.Monitor.WorstUiLatency < TimeSpan.FromSeconds(1), run.Monitor.Describe("UI"));
    }

    [WebView2Fact]
    public async Task DefaultConfiguration_BudgetsLargeWholeFiles()
    {
        var (h, big) = await BudgetHarnessAsync(); // No limits given: WebResourceLimits.Default.
        await using var _ = h;
        Assert.Same(WebResourceLimits.Default, h.Provider.Limits);
        var budget = h.Renderer.Server!.RendererBudget;
        var global = h.Provider.GlobalBudget;
        h.Package.CreateSparseFile("two.bin", 2 * Mib);

        var small = await h.EvalAsync("return [(await (await fetch('two.bin')).arrayBuffer()).byteLength, (await (await fetch('small.txt')).arrayBuffer()).byteLength];");
        Assert.Equal(2 * Mib, small[0].GetInt64());
        Assert.Equal((0L, 0L), (budget.PeakFullResponseBytes, global.PeakFullResponseBytes)); // Up to 2 MiB: not budgeted.

        var large = await h.EvalAsync("return (await (await fetch('big.bin')).arrayBuffer()).byteLength;", TimeSpan.FromMinutes(1));
        Assert.Equal(32 * Mib, large.GetInt64());
        Assert.Equal((32 * Mib, 32 * Mib), (budget.PeakFullResponseBytes, global.PeakFullResponseBytes));
        Assert.Equal((32 * Mib, 32 * Mib), (budget.MaxFullResponseBytes, global.MaxFullResponseBytes));

        await AssertServerIdleAsync(h);
        await DeleteEventuallyAsync(big);
        await h.DisposeAndVerifyAsync();
    }

    /// <summary>
    /// Mixed sizes under the default budget: 3 renderers each fetch 2 × 32, 2 × 16 and 2 × 8 MiB (budgeted) and
    /// 4 × 2 MiB (exempt) whole files at once, 30 requests and 336 MiB of budgeted bodies in all.
    /// </summary>
    [WebView2Fact]
    public async Task MixedSizeBenchmark_DefaultBudget_EveryRequestServedWithinBounds()
    {
        long[] sizes = [32 * Mib, 32 * Mib, 16 * Mib, 16 * Mib, 8 * Mib, 8 * Mib, 2 * Mib, 2 * Mib, 2 * Mib, 2 * Mib];
        output.WriteLine("configuration: default (global 32 MiB, per renderer 32 MiB, unbudgeted <= 2 MiB, queue timeout 5 s)");

        var run = await RunConcurrentFullResponsesAsync(renderers: 3, sizes, WebResourceLimits.Default);

        // No starvation: every request, large or small, is served; none waits out the queue timeout.
        Assert.All(run.Statuses, s => Assert.Equal(200, s));
        Assert.Equal(0, run.QueueTimeouts);
        AssertWithinBudgets(run, WebResourceLimits.Default);
        Assert.True(run.Monitor.PeakGrowthMb < 256, run.Monitor.Describe("memory"));
        Assert.True(run.Monitor.WorstUiLatency < TimeSpan.FromSeconds(1), run.Monitor.Describe("UI"));
    }

    private static void AssertWithinBudgets(ConcurrentRun run, WebResourceLimits limits)
    {
        Assert.InRange(run.PeakRendererBytes, 32 * Mib, limits.MaxFullResponseBytesPerRenderer);
        Assert.InRange(run.PeakGlobalBytes, 32 * Mib, limits.MaxFullResponseBytesGlobal);
    }

    private sealed record ConcurrentRun(
        int[] Statuses, HostMonitor Monitor, int MaxRendererStreams, int MaxGlobalStreams, long PeakRendererBytes, long PeakGlobalBytes,
        int QueueTimeouts);

    private Task<ConcurrentRun> RunConcurrentFullResponsesAsync(int renderers, int filesPerRenderer, WebResourceLimits? limits = null) =>
        RunConcurrentFullResponsesAsync(renderers, Enumerable.Repeat(32 * Mib, filesPerRenderer).ToArray(), limits);

    /// <summary>
    /// Each renderer's page fetches <paramref name="filesPerRenderer"/> different 32 MiB files at once, without Range,
    /// and reads every body to the end. Measures host private bytes and UI latency, samples the stream counters,
    /// then checks every slot, stream and file handle was returned before the renderers are disposed.
    /// </summary>
    private async Task<ConcurrentRun> RunConcurrentFullResponsesAsync(int renderers, long[] sizes, WebResourceLimits? limits = null)
    {
        var filesPerRenderer = sizes.Length;
        var packages = Enumerable.Range(0, renderers).Select(i => new TestPackage($"concurrent-{i}", BasicPage)).ToArray();
        await using var h = await Harness.CreateAsync(packages[0], limits);
        var all = new List<WebRenderer> { h.Renderer };
        all.AddRange(packages.Skip(1).Select(p => new WebRenderer(p.CreateContext(), h.Host.Surface, h.Provider)));
        var files = new List<string>();
        try
        {
            foreach (var (renderer, package) in all.Zip(packages))
            {
                for (var f = 0; f < filesPerRenderer; f++)
                    files.Add(package.CreateSparseFile($"full{f}.bin", sizes[f]));
                await renderer.InitializeAsync().WaitAsync(Timeout);
                await renderer.LoadAsync().WaitAsync(Timeout);
            }

            var global = h.Provider.GlobalBudget;
            int maxRenderer = 0, maxGlobal = 0;
            using var stopSampling = new CancellationTokenSource();
            var sampler = Task.Run(async () =>
            {
                while (!stopSampling.IsCancellationRequested)
                {
                    foreach (var renderer in all)
                        maxRenderer = Math.Max(maxRenderer, renderer.Server!.RendererBudget.OpenStreams);
                    maxGlobal = Math.Max(maxGlobal, global.OpenStreams);
                    await Task.Delay(2);
                }
            });
            var monitor = HostMonitor.Start(h.Host);
            var script = $$"""
                const read = async name => {
                  const t0 = performance.now();
                  const res = await fetch(name);
                  if (res.status !== 200) return { name, status: res.status, bytes: 0, ms: performance.now() - t0 };
                  const reader = res.body.getReader();
                  let bytes = 0;
                  for (;;) { const { done, value } = await reader.read(); if (done) break; bytes += value.length; }
                  return { name, status: res.status, bytes, ms: performance.now() - t0 };
                };
                return await Promise.all(Array.from({ length: {{filesPerRenderer}} }, (_, i) => read('full' + i + '.bin')));
                """;
            var results = await Task.WhenAll(all.Select(r =>
                h.Host.RunAsync(() => PageScript.EvalAsync(r.CoreWebView!, script, TimeSpan.FromMinutes(3)))));
            await monitor.StopAsync();
            await stopSampling.CancelAsync();
            await sampler;

            var items = results.SelectMany(r => r.EnumerateArray()).ToArray();
            var statuses = items.Select(i => i.GetProperty("status").GetInt32()).ToArray();
            var durations = items.Select(i => i.GetProperty("ms").GetDouble()).Order().ToArray();
            var queueTimeouts = all.Sum(r => r.Server!.RendererBudget.QueueTimeouts);
            output.WriteLine($"{renderers} renderer(s) x [{string.Join(' ', sizes.Select(z => z / Mib))}] MiB: statuses={string.Join(',', statuses)}; " +
                             $"max open streams renderer={maxRenderer} global={maxGlobal}");
            output.WriteLine(monitor.Describe("concurrent full responses"));
            output.WriteLine($"200={statuses.Count(s => s == 200)} 503={statuses.Count(s => s == 503)} queue timeouts={queueTimeouts} " +
                             $"completion ms min={durations[0]:F0} median={durations[durations.Length / 2]:F0} max={durations[^1]:F0}");
            long SizeOf(System.Text.Json.JsonElement i) => sizes[int.Parse(i.GetProperty("name").GetString()!["full".Length..^".bin".Length])];
            foreach (var group in items.GroupBy(SizeOf).OrderByDescending(g => g.Key))
            {
                var ms = group.Select(i => i.GetProperty("ms").GetDouble()).Order().ToArray();
                output.WriteLine($"  {group.Key / Mib} MiB: n={ms.Length} 200={group.Count(i => i.GetProperty("status").GetInt32() == 200)} " +
                                 $"503={group.Count(i => i.GetProperty("status").GetInt32() == 503)} completion ms min={ms[0]:F0} max={ms[^1]:F0}");
            }

            Assert.All(items.Where(i => i.GetProperty("status").GetInt32() == 200),
                i => Assert.Equal(SizeOf(i), i.GetProperty("bytes").GetInt64()));

            // Every slot, stream and file handle is back while the renderers are still alive.
            foreach (var renderer in all)
            {
                var server = renderer.Server!;
                await WaitUntilAsync(() => server.PendingCount == 0 && server.OpenStreamCount == 0 &&
                                           (server.RendererBudget.ActiveCount, server.RendererBudget.Queued, server.RendererBudget.OpenStreams) == (0, 0, 0) &&
                                           server.RendererBudget.FullResponseBytes == 0);
            }

            Assert.Equal((0, 0, 0, 0L), (global.ActiveCount, global.Queued, global.OpenStreams, global.FullResponseBytes));
            var peakRendererBytes = all.Max(r => r.Server!.RendererBudget.PeakFullResponseBytes);
            output.WriteLine($"peak full-response bytes renderer={peakRendererBytes / Mib} MiB global={global.PeakFullResponseBytes / Mib} MiB");
            foreach (var file in files)
                await DeleteEventuallyAsync(file);

            foreach (var renderer in all.Skip(1))
                await renderer.DisposeAsync().AsTask().WaitAsync(Timeout);
            await h.DisposeAndVerifyAsync();
            output.WriteLine($"private after dispose={HostMonitor.Mb(HostMonitor.PrivateBytes()):F1} MB");

            // And still zero after every renderer is disposed.
            foreach (var server in all.Select(r => r.Server!))
            {
                var b = server.RendererBudget;
                Assert.Equal((0, 0, 0, 0, 0, 0L), (server.PendingCount, server.OpenStreamCount, b.ActiveCount, b.Queued, b.OpenStreams, b.FullResponseBytes));
            }

            Assert.Equal((0, 0, 0, 0L, 0), (global.ActiveCount, global.Queued, global.OpenStreams, global.FullResponseBytes, global.ByteWaiters.Count));
            output.WriteLine("counters after dispose: pending=0 streams=0 active=0 queued=0 open=0 bytes=0 waiters=0 (all renderers and global)");
            return new ConcurrentRun(statuses, monitor, maxRenderer, maxGlobal, peakRendererBytes, global.PeakFullResponseBytes, queueTimeouts);
        }
        finally
        {
            foreach (var renderer in all.Skip(1))
                await renderer.DisposeAsync();
            foreach (var package in packages.Skip(1))
                package.Dispose();
        }
    }

    /// <summary>A page with one 32 MiB file (budgeted) and one small file, loaded and ready.</summary>
    private static async Task<(Harness H, string Big)> BudgetHarnessAsync(WebResourceLimits? limits = null)
    {
        var h = await Harness.CreateAsync(new TestPackage(BasicPage, ("small.txt", "small"u8.ToArray())), limits);
        var big = h.Package.CreateSparseFile("big.bin", 32 * Mib);
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);
        return (h, big);
    }

    /// <summary>Takes the whole global byte budget from outside the renderer, as other renderers would.</summary>
    private static async Task<ResourceLimiter> TakeGlobalBytesAsync(Harness h)
    {
        var global = h.Provider.GlobalBudget;
        var outsider = new ResourceLimiter(new ResourceBudget(1, 1, 1, maxFullResponseBytes: h.Provider.GlobalBudget.MaxFullResponseBytes), global, Timeout);
        Assert.Equal(AcquireStatus.Acquired, await outsider.ReserveBytesAsync(h.Provider.GlobalBudget.MaxFullResponseBytes, default));
        Assert.Equal(h.Provider.GlobalBudget.MaxFullResponseBytes, global.FullResponseBytes);
        return outsider;
    }

    private const string FetchBigInBackground =
        "window.big = fetch('big.bin').then(async r => ({ status: r.status, bytes: (await r.arrayBuffer()).byteLength })); return 1;";

    [WebView2Fact]
    public async Task ByteBudget_WholeFileWaitsInQueueWhileSmallFilesStillLoad_ThenIsServed()
    {
        var (h, big) = await BudgetHarnessAsync();
        await using var _ = h;
        var global = h.Provider.GlobalBudget;
        var outsider = await TakeGlobalBytesAsync(h);

        await h.EvalAsync(FetchBigInBackground);
        await WaitUntilAsync(() => global.Queued == 1 && h.Renderer.Server!.RendererBudget.Queued == 1);
        // The waiting request holds no I/O slot and no stream: other files keep loading.
        Assert.Equal((0, 0), (h.Renderer.Server!.RendererBudget.ActiveCount, h.Renderer.Server.OpenStreamCount));
        var small = await h.EvalAsync("const r = await fetch('small.txt'); return [r.status, await r.text()];");
        Assert.Equal(200, small[0].GetInt32());
        Assert.Equal("small", small[1].GetString());

        outsider.ReleaseBytes(h.Provider.GlobalBudget.MaxFullResponseBytes); // Frees the global budget for the waiting request.
        var result = await h.EvalAsync("return await window.big;", TimeSpan.FromMinutes(1));
        Assert.Equal(200, result.GetProperty("status").GetInt32());
        Assert.Equal(32 * Mib, result.GetProperty("bytes").GetInt64());

        await AssertServerIdleAsync(h);
        await DeleteEventuallyAsync(big);
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task ByteBudget_QueueTimeoutGets503AndReleasesEverything()
    {
        var (h, big) = await BudgetHarnessAsync(new WebResourceLimits { QueueTimeout = TimeSpan.FromSeconds(1) });
        await using var _ = h;
        var outsider = await TakeGlobalBytesAsync(h);
        var log = new ResponseLog();
        log.Attach(h.Renderer.Server!);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var status = await h.EvalAsync("return (await fetch('big.bin')).status;");
        output.WriteLine($"refused after {watch.ElapsedMilliseconds} ms");

        Assert.Equal(503, status.GetInt32());
        Assert.InRange(watch.ElapsedMilliseconds, 900, 9000);
        Assert.Equal(503, Assert.Single(log.For("big.bin")).Status);
        Assert.Empty(h.Provider.GlobalBudget.ByteWaiters);
        outsider.ReleaseBytes(h.Provider.GlobalBudget.MaxFullResponseBytes);
        await AssertServerIdleAsync(h);
        await DeleteEventuallyAsync(big);
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task ByteBudget_DisposeWhileRequestsWaitForBytes_CompletesThemAndReleasesEverything()
    {
        var (h, big) = await BudgetHarnessAsync(new WebResourceLimits { QueueTimeout = TimeSpan.FromSeconds(30), RequestTimeout = TimeSpan.FromSeconds(60) });
        await using var _ = h;
        var global = h.Provider.GlobalBudget;
        var outsider = await TakeGlobalBytesAsync(h);

        await h.EvalAsync("for (let i = 0; i < 8; i++) fetch('big.bin?' + i).catch(() => {}); return 1;");
        await WaitUntilAsync(() => global.ByteWaiters.Count == 8);
        var server = h.Renderer.Server!;
        Assert.Equal(8, server.PendingCount);

        await h.DisposeAndVerifyAsync();

        Assert.Equal((0, 0), (server.PendingCount, server.OpenStreamCount));
        Assert.Equal((0, 0, 0, 0L), (server.RendererBudget.ActiveCount, server.RendererBudget.Queued, server.RendererBudget.OpenStreams, server.RendererBudget.FullResponseBytes));
        Assert.Empty(global.ByteWaiters);
        Assert.Equal((0, 0, 0), (global.ActiveCount, global.Queued, global.OpenStreams));
        Assert.Equal(h.Provider.GlobalBudget.MaxFullResponseBytes, global.FullResponseBytes); // Only the outside reservations remain.
        outsider.ReleaseBytes(h.Provider.GlobalBudget.MaxFullResponseBytes);
        Assert.Equal(0, global.FullResponseBytes);
        await DeleteEventuallyAsync(big);
    }

    [WebView2Fact]
    public async Task Limiter_StillEnforcesRendererAndGlobalLimitsAcrossTwoRenderers()
    {
        var limits = new WebResourceLimits
        {
            MaxActivePerRenderer = 2,
            MaxActiveGlobal = 3,
            MaxQueuedPerRenderer = 3,
            MaxQueuedGlobal = 4,
            QueueTimeout = TimeSpan.FromSeconds(30),
            RequestTimeout = TimeSpan.FromSeconds(60)
        };
        const string HeldPath = @"held\x.txt"; // As the server reports it: a relative Windows path.
        var small = ("held/x.txt", "x"u8.ToArray());
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage, small), limits);
        using var otherPackage = new TestPackage("second-wallpaper", BasicPage, small);
        await using var other = new WebRenderer(otherPackage.CreateContext(), h.Host.Surface, h.Provider);
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);
        await other.InitializeAsync().WaitAsync(Timeout);
        await other.LoadAsync().WaitAsync(Timeout);
        var held = HoldRequests(h.Renderer.Server!, "held", out _);
        HoldRequests(other.Server!, "held", out _, held);
        var logA = new ResponseLog();
        logA.Attach(h.Renderer.Server!);
        var logB = new ResponseLog();
        logB.Attach(other.Server!);
        const string Fire = "window.statuses = Promise.all(Array.from({ length: N }, (_, i) => fetch('held/x.txt?' + i).then(r => r.status))); return 1;";
        var global = h.Provider.GlobalBudget;
        var budgetA = h.Renderer.Server!.RendererBudget;
        var budgetB = other.Server!.RendererBudget;

        // A: 2 run, 3 wait, the 6th is refused by A's own queue limit.
        await h.EvalAsync(Fire.Replace("N", "6"));
        await WaitUntilAsync(() => budgetA.ActiveCount == 2 && budgetA.Queued == 3 && logA.For(HeldPath).Length == 1);
        // B: 1 runs, 1 holds a B slot but waits for a global one (global active is full at 3), and the 3rd is
        // refused by the global queue limit although B's own queue still has room.
        await h.Host.RunAsync(() => PageScript.EvalAsync(other.CoreWebView!, Fire.Replace("N", "3")));
        await WaitUntilAsync(() => budgetB.ActiveCount == 2 && budgetB.Queued == 1 && logB.For(HeldPath).Length == 1);
        await Task.Delay(300); // Let anything that should not happen, happen.

        output.WriteLine($"A active={budgetA.ActiveCount} queued={budgetA.Queued}; B active={budgetB.ActiveCount} queued={budgetB.Queued}; " +
                         $"global active={global.ActiveCount} queued={global.Queued}");
        Assert.Equal(3, global.ActiveCount);
        Assert.Equal(4, global.Queued);
        Assert.Equal((2, 3), (budgetA.ActiveCount, budgetA.Queued));
        Assert.Equal((2, 1), (budgetB.ActiveCount, budgetB.Queued));
        Assert.Equal(503, Assert.Single(logA.For(HeldPath)).Status);
        Assert.Equal(503, Assert.Single(logB.For(HeldPath)).Status);

        held.SetResult();
        var a = await h.EvalAsync("return await window.statuses;");
        var b = await h.Host.RunAsync(() => PageScript.EvalAsync(other.CoreWebView!, "return await window.statuses;"));
        Assert.Equal(5, a.EnumerateArray().Count(e => e.GetInt32() == 200));
        Assert.Equal(2, b.EnumerateArray().Count(e => e.GetInt32() == 200));
        await WaitUntilAsync(() => other.Server.PendingCount == 0 && other.Server.OpenStreamCount == 0 &&
                                   (budgetB.ActiveCount, budgetB.Queued, budgetB.OpenStreams) == (0, 0, 0));
        await AssertServerIdleAsync(h);

        await other.DisposeAsync().AsTask().WaitAsync(Timeout);
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task ProcessFailed_DuringLoad_FailsLoadWithoutDeadlock()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(SlowImagePage, ("slow.png", [1, 2, 3])));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        var held = HoldRequests(h, "slow.png", out var entered);

        var load = h.Renderer.LoadAsync();
        await entered.Task.WaitAsync(Timeout);
        var killed = await KillRendererProcessesAsync(h);

        var error = await Assert.ThrowsAsync<WebRendererException>(() => load.WaitAsync(Timeout));
        output.WriteLine($"killed {killed} renderer process(es): {error.Message}");
        Assert.Equal(RendererState.Failed, h.Renderer.State);
        Assert.Single(h.States, RendererState.Failed);
        _ = held; // Never released: draining on dispose cancels the held request.
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task ProcessFailed_WhileRunning_MovesToFailed()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        await KillRendererProcessesAsync(h);
        await WaitUntilAsync(() => h.Renderer.State == RendererState.Failed);

        Assert.IsType<WebRendererException>(h.Renderer.LastError);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Renderer.PauseAsync());
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task Dispose_DuringInitialize_WaitsForCreationThenClosesController()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage));
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        h.Provider.AfterControllerCreated = async () => { entered.TrySetResult(); await gate.Task; };

        var init = h.Renderer.InitializeAsync();
        await entered.Task.WaitAsync(Timeout);
        Assert.Equal(1, h.Provider.PendingCreations);
        var dispose = h.Renderer.DisposeAsync().AsTask();
        await Task.Delay(300);
        Assert.False(dispose.IsCompleted, "Dispose returned before the controller being created was closed.");

        gate.SetResult();
        await dispose.WaitAsync(Timeout);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => init.WaitAsync(Timeout));
        Assert.DoesNotContain(RendererState.Failed, h.States);
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task Dispose_DuringLoad_EndsDisposedNotFailed()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(SlowImagePage, ("slow.png", [1, 2, 3])));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        HoldRequests(h, "slow.png", out var entered);
        var load = h.Renderer.LoadAsync();
        await entered.Task.WaitAsync(Timeout);

        await h.Renderer.DisposeAsync().AsTask().WaitAsync(Timeout);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load.WaitAsync(Timeout));
        Assert.DoesNotContain(RendererState.Failed, h.States);
        Assert.Equal(0, h.Renderer.Server!.PendingCount);
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task Dispose_WithManyPendingRequests_CompletesEveryDeferral()
    {
        var files = Enumerable.Range(0, 50).Select(i => ($"hold/{i}.txt", new byte[] { 1 })).ToArray();
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage, files));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);
        HoldRequests(h, "hold", out _);

        await h.EvalAsync("for (let i = 0; i < 50; i++) fetch('hold/' + i + '.txt').catch(() => {}); return 1;");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (h.Renderer.Server!.PendingCount < 50 && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        var pending = h.Renderer.Server.PendingCount;
        output.WriteLine($"pending before dispose: {pending}");
        Assert.True(pending >= 6, $"only {pending} requests reached the handler");

        await h.DisposeAndVerifyAsync();
        Assert.Equal(0, h.Renderer.Server.PendingCount);
    }

    [WebView2Fact]
    public async Task Dispose_WhileStreamIsBeingRead_ReleasesFileHandle()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage));
        // The largest file still sent whole (a larger one now gets 413 and never opens a stream).
        var big = h.Package.CreateSparseFile("big.bin", 32 * Mib);
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        // WebView2 pulls a body into the host at its own pace and the stream closes once fully read, so keep
        // several reads going to have a stream open when the renderer is disposed.
        await h.EvalAsync("""
            for (let k = 0; k < 4; k++) (async () => {
              for (;;) {
                const reader = (await fetch('big.bin')).body.getReader();
                for (;;) { const { done } = await reader.read(); if (done) break; await new Promise(r => setTimeout(r, 20)); }
              }
            })().catch(() => {});
            return 1;
            """);
        await WaitUntilAsync(() => h.Renderer.Server!.OpenStreamCount >= 1);

        await h.DisposeAndVerifyAsync();
        await DeleteEventuallyAsync(big);
    }

    [WebView2Fact]
    public async Task Dispose_DuringRepeatedRangeRequests_ReleasesFileHandle()
    {
        // Stands in for a seeking <video>: the same file is read through many Range requests.
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage));
        var big = h.Package.CreateSparseFile("media.bin", 64L * 1024 * 1024);
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        await h.EvalAsync("""
            (async () => {
              for (let i = 0; ; i++) {
                const start = (i * 1048576) % 60000000;
                await fetch('media.bin', { headers: { Range: `bytes=${start}-${start + 1048575}` } })
                  .then(r => r.arrayBuffer()).catch(() => {});
              }
            })();
            return 1;
            """);
        await Task.Delay(750);

        await h.DisposeAndVerifyAsync();
        await DeleteEventuallyAsync(big);
    }

    [WebView2Fact]
    public async Task HostWindowDestroyed_NextCallFailsAndDisposeIsClean()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(BasicPage));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        await h.Host.DestroyWindowAsync();

        await Assert.ThrowsAsync<WebRendererException>(() => h.Renderer.ResizeAsync(new RenderSize(100, 100)));
        Assert.Equal(RendererState.Failed, h.Renderer.State);
        await h.Renderer.DisposeAsync();
        output.WriteLine($"LastError after dispose: {h.Renderer.LastError?.GetType().Name}: {h.Renderer.LastError?.Message}");
        await h.DisposeAndVerifyAsync();
    }

    private static TaskCompletionSource HoldRequests(Harness h, string prefix, out TaskCompletionSource entered) =>
        HoldRequests(h.Renderer.Server!, prefix, out entered);

    private static TaskCompletionSource HoldRequests(
        WebResourceServer server, string prefix, out TaskCompletionSource entered, TaskCompletionSource? held = null)
    {
        held ??= new TaskCompletionSource();
        var hit = new TaskCompletionSource();
        entered = hit;
        server.BeforeRespond = async (path, token) =>
        {
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return;
            hit.TrySetResult();
            await held.Task.WaitAsync(token);
        };
        return held;
    }

    private static async Task<int> KillRendererProcessesAsync(Harness h)
    {
        var ids = await h.RendererProcessIdsAsync();
        Assert.NotEmpty(ids);
        foreach (var id in ids)
        {
            try
            {
                Process.GetProcessById(id).Kill();
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
        }

        return ids.Length;
    }

    /// <summary>No pending deferral, no open stream, and every renderer and global counter back at zero.</summary>
    private static async Task AssertServerIdleAsync(Harness h)
    {
        var server = h.Renderer.Server!;
        var global = h.Provider.GlobalBudget;
        await WaitUntilAsync(() => server.PendingCount == 0 && server.OpenStreamCount == 0 &&
                                   (server.RendererBudget.ActiveCount, server.RendererBudget.Queued, server.RendererBudget.OpenStreams) == (0, 0, 0) &&
                                   (global.ActiveCount, global.Queued, global.OpenStreams) == (0, 0, 0) &&
                                   server.RendererBudget.FullResponseBytes == 0 && global.FullResponseBytes == 0);
    }

    /// <summary>
    /// Writes a VP8 WebM of at least <paramref name="minimumBytes"/>. The page's own WebCodecs encoder makes a few
    /// noise key frames (noise does not compress, so frames are large); the file repeats them at 30 fps.
    /// </summary>
    private async Task<string> WriteTestMovieAsync(Harness h, string path, long minimumBytes)
    {
        const int width = 1280, height = 720, fps = 30;
        var frames = await h.EvalAsync($$"""
            const W = {{width}}, H = {{height}}, chunks = [];
            const config = { codec: 'vp8', width: W, height: H, bitrate: 40000000, framerate: {{fps}} };
            if (!(await VideoEncoder.isConfigSupported(config)).supported) throw new Error('VP8 encoding not supported');
            let failure = null;
            const encoder = new VideoEncoder({ output: c => { const b = new Uint8Array(c.byteLength); c.copyTo(b); chunks.push(b); },
                                               error: e => failure = e });
            encoder.configure(config);
            const canvas = new OffscreenCanvas(W, H), ctx = canvas.getContext('2d');
            let x = 2463534242;
            for (let i = 0; i < 8; i++) {
              const image = ctx.createImageData(W, H), d = image.data;
              for (let p = 0; p < d.length; p += 4) {
                x ^= x << 13; x ^= x >>> 17; x ^= x << 5; x >>>= 0;
                d[p] = x & 255; d[p + 1] = (x >>> 8) & 255; d[p + 2] = (x >>> 16) & 255; d[p + 3] = 255;
              }
              ctx.putImageData(image, 0, 0);
              const frame = new VideoFrame(canvas, { timestamp: i * 33333 });
              encoder.encode(frame, { keyFrame: true });
              frame.close();
            }
            await encoder.flush();
            if (failure) throw failure;
            return chunks.map(b => { let s = ''; for (let i = 0; i < b.length; i += 32768) s += String.fromCharCode(...b.subarray(i, i + 32768)); return btoa(s); });
            """, TimeSpan.FromMinutes(2));
        var keyFrames = frames.EnumerateArray().Select(f => Convert.FromBase64String(f.GetString()!)).ToArray();
        var average = keyFrames.Average(f => (double)f.Length);
        var seconds = Math.Max(20, (int)Math.Ceiling(minimumBytes / average / fps));
        WebmWriter.Write(path, keyFrames, width, height, fps, seconds * fps);
        output.WriteLine($"movie: {keyFrames.Length} key frames, average {average / 1024:F0} KiB, {seconds} s, {new FileInfo(path).Length} bytes");
        return path;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition not reached.");
            await Task.Delay(50);
        }
    }

    private static async Task DeleteEventuallyAsync(string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }
        }
    }
}
