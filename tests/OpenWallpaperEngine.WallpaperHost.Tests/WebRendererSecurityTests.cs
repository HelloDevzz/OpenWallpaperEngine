using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using OpenWallpaperEngine.Core.Tests;
using OpenWallpaperEngine.WallpaperHost.Tests.Support;
using OpenWallpaperEngine.WallpaperHost.Web;
using Xunit;

namespace OpenWallpaperEngine.WallpaperHost.Tests;

/// <summary>M3.2 security hardening against the real WebView2 Runtime.</summary>
public sealed partial class WebRendererIntegrationTests
{
    /// <summary>Collects CSP violations from the moment the page starts, before any test script runs.</summary>
    private const string ViolationRecorder =
        "<script>window.__v=[];document.addEventListener('securitypolicyviolation',e=>__v.push(e.effectiveDirective+' '+e.blockedURI));</script>";

    private const string SecurityPage = "<!doctype html><title>sec</title>" + ViolationRecorder + "<body>wallpaper</body>";

    [WebView2Fact]
    public async Task Hardening_SettingsAndControllerAreLockedDown()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(SecurityPage));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);

        var values = await h.Host.Run(() =>
        {
            var s = h.Renderer.CoreWebView!.Settings;
            return new[]
            {
                s.AreHostObjectsAllowed, s.IsWebMessageEnabled, s.AreDevToolsEnabled, s.AreDefaultContextMenusEnabled,
                s.IsStatusBarEnabled, s.IsZoomControlEnabled, s.IsPinchZoomEnabled, s.IsSwipeNavigationEnabled,
                s.AreBrowserAcceleratorKeysEnabled, s.AreDefaultScriptDialogsEnabled, s.IsBuiltInErrorPageEnabled,
                s.IsGeneralAutofillEnabled, s.IsPasswordAutosaveEnabled, h.Renderer.Controller!.AllowExternalDrop
            };
        });

        Assert.All(values, Assert.False);
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task Csp_EveryResponseStatusCarriesThePolicy()
    {
        var limits = new WebResourceLimits { RequestTimeout = TimeSpan.FromSeconds(2) };
        using var package = new TestPackage(SecurityPage, ("a.txt", "hello"u8.ToArray()), ("slow.txt", "s"u8.ToArray()));
        package.CreateSparseFile("big.bin", limits.MaxFullResponseBytes + 1);
        await using var h = await Harness.CreateAsync(package, limits);
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        h.Renderer.Server!.BeforeRespond = (path, token) => path == "slow.txt" ? Task.Delay(Timeout, token) : Task.CompletedTask;
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        var result = await h.EvalAsync($$"""
            const probe = async (url, init) => {
                const r = await fetch(url, init);
                return { status: r.status, csp: r.headers.get('content-security-policy'), ref: r.headers.get('referrer-policy') };
            };
            return [
                await probe('index.html'),
                await probe('a.txt'),
                await probe('a.txt', { headers: { Range: 'bytes=0-0' } }),
                await probe('a.txt', { headers: { Range: 'bytes=99-' } }),
                await probe('nope.txt'),
                await probe('a.txt', { method: 'POST' }),
                await probe('big.bin'),
                await probe('{{new string('x', 2100)}}'),
                await probe('slow.txt'),
            ];
            """);

        output.WriteLine(result.ToString());
        var statuses = result.EnumerateArray().Select(r => r.GetProperty("status").GetInt32()).ToArray();
        Assert.Equal([200, 200, 206, 416, 404, 405, 413, 414, 504], statuses);
        Assert.All(result.EnumerateArray(), r =>
        {
            Assert.Equal(WebContentPolicy.ContentSecurityPolicy, r.GetProperty("csp").GetString());
            Assert.Equal("no-referrer", r.GetProperty("ref").GetString());
        });
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task Workers_DedicatedSharedServiceBlobAndDataAreAllBlocked()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(SecurityPage, ("w.js", "postMessage('ran')"u8.ToArray())));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        var result = await h.EvalAsync("""
            const run = (make) => new Promise(resolve => {
                let w;
                try { w = make(); } catch (e) { resolve('threw ' + e.name); return; }
                const port = w.port ?? w;
                port.onmessage = () => resolve('ran');
                w.onerror = () => resolve('error');
                port.start?.();
                setTimeout(() => resolve('no start'), 2000);
            });
            const blob = URL.createObjectURL(new Blob(["postMessage('ran')"], { type: 'text/javascript' }));
            let service;
            try { await navigator.serviceWorker.register('w.js'); service = 'registered'; } catch (e) { service = 'rejected ' + e.name; }
            return {
                dedicated: await run(() => new Worker('w.js')),
                shared: await run(() => new SharedWorker('w.js')),
                blob: await run(() => new Worker(blob)),
                data: await run(() => new Worker("data:text/javascript,postMessage('ran')")),
                service,
                violations: __v,
            };
            """);

        output.WriteLine(result.ToString());
        foreach (var kind in new[] { "dedicated", "shared", "blob", "data" })
            Assert.NotEqual("ran", result.GetProperty(kind).GetString());
        Assert.StartsWith("rejected", result.GetProperty("service").GetString());
        var violations = result.GetProperty("violations").EnumerateArray().Select(v => v.GetString()!).ToArray();
        Assert.True(violations.Count(v => v.StartsWith("worker-src")) >= 3, string.Join(", ", violations));
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task Network_EveryChannelToOtherOriginsIsBlockedAndNoRequestDataLeaves()
    {
        using var listener = new ConnectionCounter();
        var local = $"127.0.0.1:{listener.Port}";
        await using var h = await Harness.CreateAsync(new TestPackage(SecurityPage));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        // Helpers live on window so each channel runs alone and any connection is attributed to it.
        await h.EvalAsync("""
            const wait = (ms, v) => new Promise(r => setTimeout(() => r(v), ms));
            window.t = {
                socket: (url) => new Promise(resolve => {
                    let s;
                    try { s = new WebSocket(url); } catch (e) { resolve('threw ' + e.name); return; }
                    s.onopen = () => resolve('open');
                    s.onerror = () => resolve('error');
                    wait(3000, 'pending').then(resolve);
                }),
                load: (tag, attr, url, extra) => new Promise(resolve => {
                    const el = Object.assign(document.createElement(tag), extra ?? {});
                    el.onload = () => resolve('loaded');
                    el.onerror = () => resolve('error');
                    el[attr] = url;
                    (tag === 'link' ? document.head : document.body).append(el);
                    wait(3000, 'timeout').then(resolve);
                }),
                settle: (p) => p.then(() => 'ok', e => 'rejected ' + e.name),
                xhr: (url) => new Promise(resolve => {
                    const x = new XMLHttpRequest();
                    x.onload = () => resolve('loaded');
                    x.onerror = () => resolve('error');
                    try { x.open('GET', url); x.send(); } catch (e) { resolve('threw ' + e.name); }
                }),
                source: (url) => new Promise(resolve => {
                    const s = new EventSource(url);
                    s.onopen = () => resolve('open');
                    s.onerror = () => { s.close(); resolve('error'); };
                }),
                audio: (url) => new Promise(resolve => {
                    const a = new Audio();
                    a.onerror = () => resolve('error');
                    a.oncanplay = () => resolve('loaded');
                    a.src = url;
                    wait(3000, 'timeout').then(resolve);
                }),
                form: (url) => {
                    const f = Object.assign(document.createElement('form'), { method: 'POST', action: url });
                    document.body.append(f);
                    f.submit();
                    return wait(1000, location.origin);
                },
            };
            """);

        (string Name, string Script, string Expected)[] channels =
        [
            ("ws local", $"return await t.socket('ws://{local}/');", "error"),
            ("wss local", $"return await t.socket('wss://{local}/');", "error"),
            ("ws external", "return await t.socket('ws://echo.websocket.org/');", "error"),
            ("wss external", "return await t.socket('wss://echo.websocket.org/');", "error"),
            ("fetch local", $"return await t.settle(fetch('http://{local}/fetch', {{ mode: 'no-cors' }}));", "rejected TypeError"),
            ("fetch external", "return await t.settle(fetch('https://example.com/', { mode: 'no-cors' }));", "rejected TypeError"),
            ("xhr", $"return await t.xhr('http://{local}/xhr');", "error"),
            ("eventsource", $"return await t.source('http://{local}/sse');", "error"),
            ("beacon", $"return String(navigator.sendBeacon('http://{local}/beacon', 'data'));", "*"),
            ("img", $"return await t.load('img', 'src', 'http://{local}/img.png');", "error"),
            ("script", $"return await t.load('script', 'src', 'http://{local}/s.js');", "error"),
            ("style", $"return await t.load('link', 'href', 'http://{local}/s.css', {{ rel: 'stylesheet' }});", "error"),
            ("font", $"return await t.settle(new FontFace('f', 'url(http://{local}/f.woff)').load());", "rejected NetworkError"),
            ("audio", $"return await t.audio('http://{local}/a.mp3');", "error"),
            ("prefetch", $"return await t.load('link', 'href', 'http://{local}/prefetch', {{ rel: 'prefetch' }});", "*"),
            ("form", $"return await t.form('http://{local}/form');", $"https://{h.Renderer.Origin.Host}"),
        ];

        var connections = new List<string>();
        foreach (var (name, script, expected) in channels)
        {
            var before = listener.Connections;
            var value = (await h.EvalAsync(script)).GetString();
            await Task.Delay(500);
            var opened = listener.Connections - before;
            output.WriteLine($"{name}: {value}, connections {opened}");
            if (opened > 0)
                connections.Add(name);
            if (expected != "*")
                Assert.Equal(expected, value);
        }

        var violations = (await h.EvalAsync("return __v;")).EnumerateArray().Select(v => v.GetString()!).ToArray();
        output.WriteLine(string.Join(", ", violations));
        Assert.Contains(violations, v => v.StartsWith("connect-src ws://"));
        Assert.Contains(violations, v => v.StartsWith("connect-src wss://"));
        Assert.Contains(violations, v => v.StartsWith("form-action"));
        await Task.Delay(1500);
        output.WriteLine("received: " + string.Join(" | ", listener.Received));
        // Subresource channels never connect. A blocked navigation (here the form) may still open a bare TCP
        // connection: Chromium preconnects before the navigation is cancelled (see docs/KNOWN-ISSUES.md).
        Assert.All(connections, name => Assert.Equal("form", name));
        Assert.All(listener.Received, line => Assert.Equal("(no data)", line));
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task Frames_NestedFramesAndTopLevelNavigationCannotLeaveThePackage()
    {
        using var listener = new ConnectionCounter();
        var outside = $"http://127.0.0.1:{listener.Port}";
        var page = "<!doctype html>" + ViolationRecorder + "<iframe src=\"a.html\"></iframe><iframe src=\"c.html\"></iframe>";
        var a = "<!doctype html><iframe src=\"b.html\"></iframe>";
        var b = $$"""
            <!doctype html><body>
            <iframe src="{{outside}}/nested"></iframe>
            <iframe srcdoc="<iframe src='{{outside}}/srcdoc'></iframe>"></iframe>
            <script>window.loaded = true;</script>
            """;
        // c navigates itself away; once blocked it shows an error page, so it is only checked through the listener.
        var c = $"<!doctype html><script>setTimeout(() => {{ location.href = '{outside}/self'; }}, 100);</script>";
        await using var h = await Harness.CreateAsync(new TestPackage(page,
            ("a.html", System.Text.Encoding.UTF8.GetBytes(a)), ("b.html", System.Text.Encoding.UTF8.GetBytes(b)),
            ("c.html", System.Text.Encoding.UTF8.GetBytes(c))));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        var result = await h.EvalAsync($$"""
            await new Promise(r => setTimeout(r, 1500));
            const nested = frames[0].frames[0];
            const out = { nestedLoaded: nested.loaded === true, nestedHref: nested.location.href };
            for (const url of ['data:text/html,x', URL.createObjectURL(new Blob(['x'], { type: 'text/html' })), 'file:///C:/Windows/win.ini', '{{outside}}/top']) {
                location.href = url;
                await new Promise(r => setTimeout(r, 500));
            }
            out.origin = location.origin;
            return out;
            """);

        await Task.Delay(1500);
        output.WriteLine($"{result} connections={listener.Connections} received: {string.Join(" | ", listener.Received)}");
        Assert.True(result.GetProperty("nestedLoaded").GetBoolean());
        Assert.StartsWith($"https://{h.Renderer.Origin.Host}/b.html", result.GetProperty("nestedHref").GetString());
        Assert.Equal($"https://{h.Renderer.Origin.Host}", result.GetProperty("origin").GetString());
        // Blocked navigations may preconnect (bare TCP, see docs/KNOWN-ISSUES.md); no request line or body is ever sent.
        Assert.All(listener.Received, line => Assert.Equal("(no data)", line));
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task ExternalUriScheme_IsNeverLaunched()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(SecurityPage));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        // ms-settings: is registered on every Windows install; if a launch slipped through, Settings would open.
        static int[] SettingsProcesses() => System.Diagnostics.Process.GetProcessesByName("SystemSettings").Select(p => p.Id).ToArray();
        var settingsBefore = SettingsProcesses();
        var result = await h.EvalAsync("""
            const frame = Object.assign(document.createElement('iframe'), { src: 'ms-settings:about' });
            document.body.append(frame);
            const popup = window.open('ms-settings:about');
            location.href = 'ms-settings:about';
            await new Promise(r => setTimeout(r, 1500));
            return { origin: location.origin, popup: popup === null };
            """);

        await Task.Delay(1000);
        var started = SettingsProcesses().Except(settingsBefore).ToArray();
        // NavigationStarting/FrameNavigationStarting cancel these first, so LaunchingExternalUriScheme is a second
        // layer that the Runtime did not raise in this test; the count is logged, not asserted.
        output.WriteLine($"{result} blocked={h.Renderer.Blocked} new SystemSettings processes={started.Length}");
        Assert.Empty(started);
        Assert.Equal($"https://{h.Renderer.Origin.Host}", result.GetProperty("origin").GetString());
        Assert.True(result.GetProperty("popup").GetBoolean());
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task ExternalUriScheme_SecondLayerCancelsTheLaunchWhenNavigationGetsThrough()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(SecurityPage));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        // Test only: a handler added after the renderer's undoes its cancel for ms-settings:, so the request
        // reaches LaunchingExternalUriScheme and the renderer's second layer must stop it.
        await h.Host.Run(() =>
        {
            h.Renderer.CoreWebView!.NavigationStarting += (_, e) =>
            {
                if (e.Uri.StartsWith("ms-settings:", StringComparison.Ordinal))
                    e.Cancel = false;
            };
            return 0;
        });
        await h.Renderer.LoadAsync().WaitAsync(Timeout);
        static int[] SettingsProcesses() => System.Diagnostics.Process.GetProcessesByName("SystemSettings").Select(p => p.Id).ToArray();
        var settingsBefore = SettingsProcesses();

        await h.EvalAsync("location.href = 'ms-settings:about'; await new Promise(r => setTimeout(r, 1500)); return 0;");

        await Task.Delay(1000);
        var started = SettingsProcesses().Except(settingsBefore).ToArray();
        output.WriteLine($"blocked={h.Renderer.Blocked} new SystemSettings processes={started.Length}");
        Assert.Equal(1, h.Renderer.Blocked.ExternalLaunches);
        Assert.Empty(started);
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task ScreenCapture_IsCancelledByTheHost()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(SecurityPage));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        var result = await h.EvalAsync("""
            try { await navigator.mediaDevices.getDisplayMedia({ video: true }); return 'captured'; }
            catch (e) { return e.name; }
            """);

        output.WriteLine($"{result} blocked={h.Renderer.Blocked}");
        Assert.Equal("NotAllowedError", result.GetString());
        Assert.Equal(1, h.Renderer.Blocked.ScreenCaptures);
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task Downloads_AreCancelled()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(SecurityPage, ("data.bin", new byte[16])));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        await h.EvalAsync("""
            const click = (href) => { const a = Object.assign(document.createElement('a'), { href, download: 'x.bin' }); document.body.append(a); a.click(); };
            click('data.bin');
            await new Promise(r => setTimeout(r, 500));
            click(URL.createObjectURL(new Blob(['secret'])));
            await new Promise(r => setTimeout(r, 1500));
            """);

        output.WriteLine($"blocked={h.Renderer.Blocked}");
        Assert.True(h.Renderer.Blocked.Downloads >= 1, $"downloads {h.Renderer.Blocked.Downloads}");
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task Permissions_AreAllDenied()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(SecurityPage));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        var result = await h.EvalAsync("""
            const settle = (p) => p.then(() => 'granted', e => e.name ?? String(e));
            return {
                geolocation: await new Promise(r => navigator.geolocation.getCurrentPosition(() => r('granted'), e => r('denied ' + e.code))),
                notification: await Notification.requestPermission(),
                media: await settle(navigator.mediaDevices.getUserMedia({ video: true, audio: true })),
                clipboard: await settle(navigator.clipboard.readText()),
            };
            """);

        output.WriteLine($"{result} blocked={h.Renderer.Blocked}");
        Assert.StartsWith("denied", result.GetProperty("geolocation").GetString());
        Assert.NotEqual("granted", result.GetProperty("notification").GetString());
        Assert.NotEqual("granted", result.GetProperty("media").GetString());
        Assert.NotEqual("granted", result.GetProperty("clipboard").GetString());
        Assert.True(h.Renderer.Blocked.Permissions >= 1, $"permissions {h.Renderer.Blocked.Permissions}");
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task ScriptDialogs_ReturnAtOnceWithoutShowingAnything()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(SecurityPage));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        var result = await h.EvalAsync("""
            const started = performance.now();
            alert('a');
            const confirmed = confirm('c');
            const prompted = prompt('p', 'default');
            return { confirmed, prompted, ms: performance.now() - started };
            """, TimeSpan.FromSeconds(10));

        output.WriteLine($"{result} blocked={h.Renderer.Blocked}");
        Assert.False(result.GetProperty("confirmed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("prompted").ValueKind);
        Assert.Equal(3, h.Renderer.Blocked.Dialogs);
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task LocalFiles_OutsideThePackageCannotBeRead()
    {
        using var outside = new TemporaryDirectory();
        var secret = Path.Combine(outside.Path, "secret.txt");
        File.WriteAllText(secret, "local secret");
        var url = new Uri(secret).AbsoluteUri;
        await using var h = await Harness.CreateAsync(new TestPackage(SecurityPage));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        var result = await h.EvalAsync($$"""
            const url = '{{url}}';
            const fetched = await fetch(url).then(r => r.text(), e => 'rejected ' + e.name);
            const xhr = await new Promise(r => { const x = new XMLHttpRequest(); x.onload = () => r(x.responseText); x.onerror = () => r('error'); try { x.open('GET', url); x.send(); } catch (e) { r('threw ' + e.name); } });
            const img = await new Promise(r => { const i = new Image(); i.onload = () => r('loaded'); i.onerror = () => r('error'); i.src = url; });
            const frame = Object.assign(document.createElement('iframe'), { src: url });
            document.body.append(frame);
            await new Promise(r => setTimeout(r, 1000));
            let frameText;
            try { frameText = frame.contentDocument?.body?.innerText ?? 'no access'; } catch (e) { frameText = 'threw ' + e.name; }
            return { fetched, xhr, img, frameText };
            """);

        output.WriteLine(result.ToString());
        Assert.DoesNotContain("local secret", result.ToString());
        Assert.StartsWith("rejected", result.GetProperty("fetched").GetString());
        Assert.Equal("error", result.GetProperty("img").GetString());
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task HostBridge_PageCannotReachHostObjectsOrPostMessages()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(SecurityPage));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        // The renderer never adds host objects; add one here to prove AreHostObjectsAllowed=false keeps it out of reach.
        var probe = new HostProbe();
        var messages = 0;
        await h.Host.Run(() =>
        {
            var core = h.Renderer.CoreWebView!;
            core.AddHostObjectToScript("probe", probe);
            core.WebMessageReceived += (_, _) => Interlocked.Increment(ref messages);
            return 0;
        });
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        var result = await h.EvalAsync("""
            const webview = window.chrome?.webview;
            const attempt = async (f) => { try { return 'returned ' + String(await f()); } catch (e) { return 'threw ' + e.name; } };
            return {
                post: await attempt(() => webview.postMessage('hi')),
                async: await attempt(async () => (await webview.hostObjects.probe).Touch()),
                sync: await attempt(() => webview.hostObjects.sync.probe.Touch()),
            };
            """);

        await Task.Delay(500);
        output.WriteLine($"{result} messages={Volatile.Read(ref messages)}");
        // The SDK says postMessage throws when web messages are off; Runtime 158 returns undefined instead.
        // What matters is that nothing reaches the host.
        Assert.Equal(0, Volatile.Read(ref messages));
        Assert.StartsWith("threw", result.GetProperty("async").GetString());
        Assert.StartsWith("threw", result.GetProperty("sync").GetString());
        Assert.Equal(0, probe.Touched);
        await h.DisposeAndVerifyAsync();
    }

    [WebView2Fact]
    public async Task Sandbox_RendererProcessesRunBelowMediumIntegrity()
    {
        await using var h = await Harness.CreateAsync(new TestPackage(SecurityPage));
        await h.Renderer.InitializeAsync().WaitAsync(Timeout);
        await h.Renderer.LoadAsync().WaitAsync(Timeout);

        var pids = await h.RendererProcessIdsAsync();
        var levels = pids.Select(IntegrityLevel.Of).ToArray();
        var own = IntegrityLevel.Of(Environment.ProcessId);

        output.WriteLine($"host=0x{own:X} renderers={string.Join(", ", levels.Select(l => $"0x{l:X}"))}");
        Assert.NotEmpty(pids);
        // An unsandboxed renderer would run at the host's level (Medium, 0x2000 or higher).
        Assert.True(own >= IntegrityLevel.Medium, $"host level 0x{own:X}");
        Assert.All(levels, level => Assert.True(level < IntegrityLevel.Medium, $"renderer level 0x{level:X}"));
        await h.DisposeAndVerifyAsync();
    }

    /// <summary>Reads a process's mandatory integrity level (the RID of its token's label SID).</summary>
    private static class IntegrityLevel
    {
        public const int Medium = 0x2000;

        public static int Of(int processId)
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            if (!OpenProcessToken(process.Handle, 0x0008 /* TOKEN_QUERY */, out var token))
                throw new System.ComponentModel.Win32Exception();
            try
            {
                GetTokenInformation(token, 25 /* TokenIntegrityLevel */, 0, 0, out var size);
                var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformation(token, 25, buffer, size, out _))
                        throw new System.ComponentModel.Win32Exception();
                    var sid = System.Runtime.InteropServices.Marshal.ReadIntPtr(buffer); // TOKEN_MANDATORY_LABEL.Label.Sid
                    var count = System.Runtime.InteropServices.Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                    return System.Runtime.InteropServices.Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
                }
                finally
                {
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseHandle(token);
            }
        }

        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(nint process, uint access, out nint token);

        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(nint token, int infoClass, nint info, int length, out int returned);

        [System.Runtime.InteropServices.DllImport("advapi32.dll")]
        private static extern nint GetSidSubAuthorityCount(nint sid);

        [System.Runtime.InteropServices.DllImport("advapi32.dll")]
        private static extern nint GetSidSubAuthority(nint sid, uint index);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool CloseHandle(nint handle);
    }

    /// <summary>A COM-visible host object; Touched counts calls that reached the host.</summary>
    [System.Runtime.InteropServices.ClassInterface(System.Runtime.InteropServices.ClassInterfaceType.AutoDual)]
    [System.Runtime.InteropServices.ComVisible(true)]
    public sealed class HostProbe
    {
        private int _touched;

        public int Touched => Volatile.Read(ref _touched);

        public int Touch() => Interlocked.Increment(ref _touched);
    }

    /// <summary>
    /// A TCP listener on loopback standing in for another origin. Counts connections and records the first line each one sends, so a bare
    /// connection (TCP handshake only) can be told apart from a request that carried a path or a body.
    /// </summary>
    private sealed class ConnectionCounter : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _received = new();
        private int _connections;

        public ConnectionCounter()
        {
            _listener.Start();
            _ = AcceptAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Connections => Volatile.Read(ref _connections);

        /// <summary>First line received on each connection, or "(no data)".</summary>
        public string[] Received => _received.ToArray();

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref _connections);
                    _ = ReadFirstLineAsync(client);
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Stopped.
            }
        }

        private async Task ReadFirstLineAsync(TcpClient client)
        {
            using (client)
            {
                var buffer = new byte[512];
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    var read = await client.GetStream().ReadAsync(buffer, timeout.Token);
                    var text = System.Text.Encoding.ASCII.GetString(buffer, 0, read);
                    _received.Enqueue(read == 0 ? "(no data)" : text.Split('\n')[0].TrimEnd('\r'));
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
                {
                    _received.Enqueue("(no data)");
                }
            }
        }

        public void Dispose() => _listener.Stop();
    }
}
