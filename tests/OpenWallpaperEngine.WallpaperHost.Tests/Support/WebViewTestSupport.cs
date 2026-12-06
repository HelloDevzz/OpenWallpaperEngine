using System.Collections.Concurrent;
using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using OpenWallpaperEngine.Core.Library;
using OpenWallpaperEngine.Core.Rendering;
using OpenWallpaperEngine.Core.Tests;
using OpenWallpaperEngine.WallpaperHost.Web;
using Xunit;

namespace OpenWallpaperEngine.WallpaperHost.Tests.Support;

/// <summary>A theory that, like <see cref="WebView2FactAttribute"/>, runs only when a WebView2 Runtime is installed.</summary>
internal sealed class WebView2TheoryAttribute : TheoryAttribute
{
    public WebView2TheoryAttribute()
    {
        if (WebView2FactAttribute.MissingReason is not null)
            Skip = WebView2FactAttribute.MissingReason;
    }
}

/// <summary>
/// An experimental stress test: skipped unless the environment variable <c>OPENWALLPAPERENGINE_STRESS_TESTS</c> is
/// <c>1</c>, and like <see cref="WebView2FactAttribute"/> only when a WebView2 Runtime is installed.
/// </summary>
internal sealed class WebView2StressFactAttribute : FactAttribute
{
    public WebView2StressFactAttribute()
    {
        if (WebView2FactAttribute.MissingReason is not null)
            Skip = WebView2FactAttribute.MissingReason;
        else if (Environment.GetEnvironmentVariable("OPENWALLPAPERENGINE_STRESS_TESTS") != "1")
            Skip = "Stress test: set OPENWALLPAPERENGINE_STRESS_TESTS=1 to run.";
    }
}

/// <summary>Runs only when a WebView2 Runtime is installed; otherwise skipped with the reason.</summary>
internal sealed class WebView2FactAttribute : FactAttribute
{
    internal static readonly string? MissingReason = Probe();

    public WebView2FactAttribute()
    {
        if (MissingReason is not null)
            Skip = MissingReason;
    }

    private static string? Probe()
    {
        try
        {
            return string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString())
                ? "WebView2 Runtime not found."
                : null;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            return "WebView2 Runtime not found.";
        }
    }
}

/// <summary>Integration tests share one collection so only one WebView2 test runs at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WebView2Collection
{
    public const string Name = "WebView2";
}

/// <summary>
/// An STA thread with a WPF dispatcher and a hidden top-level window the test owns, like a real host.
/// Records exceptions that escape the dispatcher.
/// </summary>
internal sealed class StaHost : IAsyncDisposable
{
    private readonly Thread _thread;
    private HwndSource? _window;

    private StaHost(Thread thread) => _thread = thread;

    public Dispatcher Dispatcher { get; private set; } = null!;

    public SynchronizationContext Context { get; private set; } = null!;

    public nint Handle { get; private set; }

    public ConcurrentQueue<Exception> DispatcherErrors { get; } = new();

    public WebViewSurface Surface => new(Handle, Context);

    public static Task<StaHost> StartAsync()
    {
        var ready = new TaskCompletionSource<StaHost>(TaskCreationOptions.RunContinuationsAsynchronously);
        StaHost? host = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var context = new DispatcherSynchronizationContext(dispatcher);
                SynchronizationContext.SetSynchronizationContext(context);
                dispatcher.UnhandledException += (_, e) =>
                {
                    host!.DispatcherErrors.Enqueue(e.Exception);
                    e.Handled = true;
                };
                var window = new HwndSource(new HwndSourceParameters("OpenWallpaperEngine test host", 800, 600)
                {
                    WindowStyle = unchecked((int)0x80000000) // WS_POPUP, never shown.
                });
                host!.Dispatcher = dispatcher;
                host.Context = context;
                host._window = window;
                host.Handle = window.Handle;
                ready.SetResult(host);
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                ready.TrySetException(ex);
            }
        });
        host = new StaHost(thread);
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return ready.Task;
    }

    public Task RunAsync(Func<Task> action) => Dispatcher.InvokeAsync(action).Task.Unwrap();

    public Task<T> RunAsync<T>(Func<Task<T>> action) => Dispatcher.InvokeAsync(action).Task.Unwrap();

    public Task<T> Run<T>(Func<T> action) => Dispatcher.InvokeAsync(action).Task;

    /// <summary>Destroys the host window, as a host would on its own schedule.</summary>
    public Task DestroyWindowAsync() => Dispatcher.InvokeAsync(() => _window?.Dispose()).Task;

    public async ValueTask DisposeAsync()
    {
        if (Dispatcher.HasShutdownStarted)
            return;
        await Dispatcher.InvokeAsync(() => _window?.Dispose());
        Dispatcher.InvokeShutdown();
        _thread.Join(TimeSpan.FromSeconds(10));
    }
}

/// <summary>A wallpaper package on disk, loaded through the real library loader.</summary>
internal sealed class TestPackage : IDisposable
{
    private readonly TemporaryDirectory _temp = new();

    public TestPackage(string indexHtml, params (string Name, byte[] Content)[] files)
        : this("test-wallpaper", indexHtml, files)
    {
    }

    /// <summary>A package with its own <paramref name="id"/>, so it gets its own origin.</summary>
    public TestPackage(string id, string indexHtml, params (string Name, byte[] Content)[] files)
    {
        Folder = _temp.CreatePackage("pkg", $$"""{ "id": "{{id}}", "title": "Test", "type": "web", "entry": "index.html" }""");
        File.WriteAllText(Path.Combine(Folder, "index.html"), indexHtml);
        foreach (var (name, content) in files)
        {
            var path = Path.Combine(Folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
        }

        Manifest = Assert.Single(new WallpaperLibraryService().Load(_temp.Path));
        UserDataFolder = Path.Combine(_temp.Path, "udf");
    }

    public string Folder { get; }

    public string UserDataFolder { get; }

    public Core.Models.WallpaperManifest Manifest { get; }

    public RendererContext CreateContext() =>
        new(Manifest, new MonitorInfo("TEST", 0, 0, 800, 600, 1.0, IsPrimary: true));

    public string CreateSparseFile(string name, long length)
    {
        var path = Path.Combine(Folder, name);
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write);
        file.SetLength(length);
        return path;
    }

    public void Dispose()
    {
        // WebView2 may still release the user data folder for a moment after its process exits.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _temp.Dispose();
                return;
            }
            catch (Exception) when (attempt < 50)
            {
                Thread.Sleep(200);
            }
            catch (Exception)
            {
                return; // Temp folder; leaving it behind must not fail the test.
            }
        }
    }
}

internal static class PageScript
{
    /// <summary>
    /// Runs an async JavaScript body in the page and returns its JSON result. ExecuteScriptAsync does not await
    /// promises, so the result is parked on window and polled. Call on the UI thread.
    /// </summary>
    public static async Task<JsonElement> EvalAsync(CoreWebView2 core, string asyncBody, TimeSpan? timeout = null)
    {
        var key = "__t" + Guid.NewGuid().ToString("N");
        await core.ExecuteScriptAsync(
            $"window.{key}=null;(async()=>{{{asyncBody}}})().then(v=>window.{key}={{ok:true,v:v===undefined?null:v}},e=>window.{key}={{ok:false,e:String(e)}});");
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (DateTime.UtcNow < deadline)
        {
            var json = await core.ExecuteScriptAsync($"JSON.stringify(window.{key})");
            var text = JsonSerializer.Deserialize<string>(json);
            if (text is not null and not "null")
            {
                var result = JsonDocument.Parse(text).RootElement;
                if (!result.GetProperty("ok").GetBoolean())
                    throw new InvalidOperationException("Page script failed: " + result.GetProperty("e").GetString());
                return result.GetProperty("v");
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("Page script did not finish.");
    }
}

/// <summary>Collects unobserved task exceptions for the duration of a test.</summary>
internal sealed class UnobservedExceptions : IDisposable
{
    private readonly ConcurrentQueue<Exception> _errors = new();

    public UnobservedExceptions() => TaskScheduler.UnobservedTaskException += OnUnobserved;

    public IReadOnlyCollection<Exception> Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return _errors.ToArray();
    }

    public void Dispose() => TaskScheduler.UnobservedTaskException -= OnUnobserved;

    private void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e) => _errors.Enqueue(e.Exception);
}
