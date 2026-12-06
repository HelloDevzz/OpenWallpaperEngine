using System.Collections.Concurrent;
using Microsoft.Web.WebView2.Core;
using OpenWallpaperEngine.Core.Library;

namespace OpenWallpaperEngine.WallpaperHost.Web;

/// <summary>
/// Serves one renderer's package through <c>WebResourceRequested</c>. Requests for the package origin are
/// re-validated on every request with <see cref="WallpaperLibraryService.ResolveEntryPath"/>; every other
/// http(s) request raised for the page is refused with 403, so the request itself is never sent. Chromium may
/// still preconnect to the host of a blocked navigation (docs/KNOWN-ISSUES.md).
/// </summary>
/// <remarks>
/// The event handler runs on the UI thread and does no I/O; file checks and opens run on the thread pool
/// under <see cref="ResourceLimiter"/>. Every path sets a response before completing a deferral.
/// </remarks>
internal sealed class WebResourceServer
{
    private const string Filter = "*";

    private readonly CoreWebView2Environment _environment;
    private readonly string _hostName;
    private readonly string _packageFolder;
    private readonly WebResourceLimits _limits;
    private readonly ResourceLimiter _limiter;
    private readonly SynchronizationContext _ui;
    private readonly CancellationTokenSource _cancel = new();
    private readonly ConcurrentDictionary<RequestSlot, byte> _pending = new();
    private readonly ConcurrentDictionary<ResponseStream, byte> _streams = new();
    private readonly ConcurrentDictionary<Task, byte> _work = new();
    private volatile bool _accepting = true;
    private int _foreignRefused;

    public WebResourceServer(
        CoreWebView2Environment environment,
        string hostName,
        string packageFolder,
        WebResourceLimits limits,
        ResourceBudget globalBudget,
        SynchronizationContext ui)
    {
        _environment = environment;
        _hostName = hostName;
        _packageFolder = packageFolder;
        _limits = limits;
        RendererBudget = ResourceBudget.ForRenderer(limits);
        _limiter = new ResourceLimiter(RendererBudget, globalBudget, limits.QueueTimeout);
        _ui = ui;
    }

    /// <summary>Test seam: awaited on the thread pool (holding an I/O slot) before a package file is opened.</summary>
    internal Func<string, CancellationToken, Task>? BeforeRespond { get; set; }

    /// <summary>Test seam: called on the thread pool with each package request's path, Range header and response.</summary>
    internal Action<string, string?, WebResponse>? Responded { get; set; }

    /// <summary>This renderer's counters, for tests that check every slot was returned.</summary>
    internal ResourceBudget RendererBudget { get; }

    public int PendingCount => _pending.Count;

    public int OpenStreamCount => _streams.Count;

    /// <summary>Requests for other origins that reached this handler and were refused with 403.</summary>
    public int RefusedForeignRequests => Volatile.Read(ref _foreignRefused);

    public void Attach(CoreWebView2 core)
    {
        // Document covers the page, its frames and dedicated workers. No SharedWorker/ServiceWorker filter: the
        // SDK says to add those on only one CoreWebView2 per profile, and CSP worker-src 'none' stops every worker.
        core.AddWebResourceRequestedFilter(Filter, CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.Document);
        core.WebResourceRequested += OnWebResourceRequested;
    }

    public void Detach(CoreWebView2 core)
    {
        core.WebResourceRequested -= OnWebResourceRequested;
        core.RemoveWebResourceRequestedFilter(Filter, CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.Document);
    }

    /// <summary>
    /// Dispose steps 1–3: stop accepting, cancel running work, and finish every pending deferral with 503.
    /// Waits up to <paramref name="timeout"/> for background work. Call on the UI thread, before closing the controller.
    /// </summary>
    public async Task DrainAsync(TimeSpan timeout)
    {
        _accepting = false;
        _cancel.Cancel();
        foreach (var slot in _pending.Keys)
        {
            if (slot.TryCancel(WebResponse.Error(503, "Service Unavailable")))
                _pending.TryRemove(slot, out _);
        }

        await Task.WhenAny(Task.WhenAll(_work.Keys), Task.Delay(timeout));
        // Let results the workers already posted to this thread run; they lose to the cancellation above
        // and close their own streams.
        await Task.Yield();
    }

    /// <summary>Dispose step 5: asks every handed-out stream to close (at once, or after its running read).</summary>
    public void CloseStreams()
    {
        foreach (var stream in _streams.Keys)
            stream.RequestClose();
    }

    /// <summary>True once every handed-out stream has closed its file, false after <paramref name="timeout"/>.</summary>
    public async Task<bool> WaitForStreamsClosedAsync(TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!_streams.IsEmpty)
        {
            if (Environment.TickCount64 >= deadline)
                return false;
            await Task.Delay(20);
        }

        return true;
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (!_accepting)
        {
            RespondNow(args, WebResponse.Error(503, "Service Unavailable"));
            return;
        }

        var request = args.Request;
        var status = WebContentPolicy.TryGetRelativePath(
            request.Uri, _hostName, _limits.MaxUriLength, _limits.MaxPathDepth, out var relativePath);
        if (status != RequestPathStatus.Ok)
        {
            if (status == RequestPathStatus.ForeignOrigin)
                Interlocked.Increment(ref _foreignRefused);
            RespondNow(args, status switch
            {
                RequestPathStatus.TooLong => WebResponse.Error(414, "URI Too Long"),
                RequestPathStatus.ForeignOrigin => WebResponse.Error(403, "Forbidden"),
                _ => WebResponse.Error(404, "Not Found")
            });
            return;
        }

        if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            RespondNow(args, WebResponse.Error(405, "Method Not Allowed"));
            return;
        }

        var range = request.Headers.Contains("Range") ? request.Headers.GetHeader("Range") : null;
        var slot = new RequestSlot(new DeferralSink(args, args.GetDeferral(), _environment));
        _pending[slot] = 0;
        StartTimeout(slot);

        var work = Task.Run(() => ServeAsync(slot, relativePath, range));
        _work[work] = 0;
        _ = work.ContinueWith(static (task, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(task, out _),
            _work, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task ServeAsync(RequestSlot slot, string relativePath, string? range)
    {
        WebResponse response;
        try
        {
            response = await RespondAsync(relativePath, range).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            response = WebResponse.Error(503, "Service Unavailable");
        }
        catch (Exception)
        {
            response = WebResponse.Error(500, "Internal Server Error");
        }

        Responded?.Invoke(relativePath, range, response);
        Post(() => Finish(slot, response));
    }

    private async Task<WebResponse> RespondAsync(string relativePath, string? range)
    {
        FilePlan plan;
        if (await _limiter.AcquireAsync(_cancel.Token).ConfigureAwait(false) != AcquireStatus.Acquired)
            return Unavailable;
        try
        {
            if (BeforeRespond is { } hook)
                await hook(relativePath, _cancel.Token).ConfigureAwait(false);
            _cancel.Token.ThrowIfCancellationRequested();
            if (Plan(relativePath, range, out plan) is { } refused)
                return refused;
            if (!NeedsByteBudget(plan))
                return Open(plan, reservedBytes: 0);
        }
        finally
        {
            _limiter.Release();
        }

        // A large whole-file body: reserve its bytes before opening the file. Waiting holds no I/O slot, so
        // small files keep loading meanwhile.
        if (await _limiter.ReserveBytesAsync(plan.Count, _cancel.Token).ConfigureAwait(false) != AcquireStatus.Acquired)
            return Unavailable;
        WebResponse? response = null;
        try
        {
            if (await _limiter.AcquireAsync(_cancel.Token).ConfigureAwait(false) != AcquireStatus.Acquired)
                return Unavailable;
            try
            {
                _cancel.Token.ThrowIfCancellationRequested();
                response = Open(plan, plan.Count);
                return response;
            }
            finally
            {
                _limiter.Release();
            }
        }
        finally
        {
            // Once a stream exists it owns the reservation and returns it when it closes.
            if (response?.Content is null)
                _limiter.ReleaseBytes(plan.Count);
        }
    }

    private static WebResponse Unavailable => WebResponse.Error(503, "Service Unavailable");

    private bool NeedsByteBudget(FilePlan plan) =>
        plan.Kind == RangeKind.Full && plan.Count > _limits.MaxUnbudgetedFullResponseBytes;

    /// <summary>Checks the path and the file's length and decides what to send, without opening the file.</summary>
    /// <returns>A final response (404, 403, 413, 416), or null when <paramref name="plan"/> says what to send.</returns>
    private WebResponse? Plan(string relativePath, string? range, out FilePlan plan)
    {
        plan = default;
        var code = WallpaperLibraryService.ResolveEntryPath(_packageFolder, relativePath, out var fullPath);
        if (code is PackageErrorCode.EntryFileNotFound or PackageErrorCode.EntryIsDirectory)
            return WebResponse.Error(404, "Not Found");
        if (code != PackageErrorCode.None)
            return WebResponse.Error(403, "Forbidden");

        long length;
        try
        {
            length = new FileInfo(fullPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NotOpened(ex);
        }

        var kind = HttpRange.Parse(range, length, _limits.MaxFullResponseBytes, _limits.MaxRangeChunkBytes,
            out var start, out var count);
        if (kind == RangeKind.TooLarge)
            // Accept-Ranges tells the page the same file can still be read with Range requests.
            return new WebResponse(413, "Content Too Large",
                "Content-Length: 0\nAccept-Ranges: bytes\nCache-Control: no-store\nX-Content-Type-Options: nosniff");
        if (kind == RangeKind.Unsatisfiable)
            return new WebResponse(416, "Range Not Satisfiable",
                $"Content-Length: 0\nContent-Range: bytes */{length}\nX-Content-Type-Options: nosniff");

        plan = new FilePlan(fullPath, kind, start, count, length);
        return null;
    }

    /// <summary>Opens the planned file. The stream never serves more than the planned (and reserved) byte count.</summary>
    private WebResponse Open(FilePlan plan, long reservedBytes)
    {
        if (!_limiter.TryAddStream())
            return Unavailable;

        FileStream? file = null;
        try
        {
            file = new FileStream(plan.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            var stream = new ResponseStream(file, plan.Start, plan.Count, s => OnStreamClosed(s, reservedBytes));
            var headers =
                $"Content-Type: {WebContentPolicy.GetContentType(plan.FullPath)}\n" +
                $"Content-Length: {plan.Count}\n" +
                "Accept-Ranges: bytes\n" +
                "Cache-Control: no-cache\n" +
                "X-Content-Type-Options: nosniff";
            return plan.Kind == RangeKind.Partial
                ? new WebResponse(206, "Partial Content",
                    headers + $"\nContent-Range: bytes {plan.Start}-{plan.Start + plan.Count - 1}/{plan.Length}", stream)
                : new WebResponse(200, "OK", headers, stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            file?.Dispose();
            _limiter.RemoveStream();
            return NotOpened(ex);
        }
    }

    private static WebResponse NotOpened(Exception ex) =>
        ex is FileNotFoundException or DirectoryNotFoundException
            ? WebResponse.Error(404, "Not Found")
            : WebResponse.Error(403, "Forbidden");

    /// <summary>What to send for one request: a whole file (Full) or one chunk of it (Partial).</summary>
    private readonly record struct FilePlan(string FullPath, RangeKind Kind, long Start, long Count, long Length);

    /// <summary>Runs on the UI thread. Only the winner of the slot hands the stream to WebView2.</summary>
    private void Finish(RequestSlot slot, WebResponse response)
    {
        _pending.TryRemove(slot, out _);
        var stream = response.Content;
        if (!slot.TryComplete(response) || slot.SinkError is not null)
        {
            // Late result (timeout or disposal won) or WebView2 refused it: nobody else will read this stream.
            stream?.RequestClose();
            return;
        }

        if (stream is null)
            return;
        _streams[stream] = 0;
        if (stream.IsClosed)
            _streams.TryRemove(stream, out _);
    }

    private void OnStreamClosed(ResponseStream stream, long reservedBytes)
    {
        _streams.TryRemove(stream, out _);
        _limiter.RemoveStream();
        if (reservedBytes > 0)
            _limiter.ReleaseBytes(reservedBytes);
    }

    private void StartTimeout(RequestSlot slot)
    {
        _ = Task.Delay(_limits.RequestTimeout, _cancel.Token).ContinueWith(task =>
        {
            if (!task.IsCanceled)
            {
                Post(() =>
                {
                    if (slot.TryCancel(WebResponse.Error(504, "Gateway Timeout")))
                        _pending.TryRemove(slot, out _);
                });
            }
        }, TaskScheduler.Default);
    }

    private void RespondNow(CoreWebView2WebResourceRequestedEventArgs args, WebResponse response) =>
        args.Response = CreateResponse(_environment, response with { Content = null });

    /// <summary>The only place responses are created, so every one of them carries the security headers.</summary>
    private static CoreWebView2WebResourceResponse CreateResponse(CoreWebView2Environment environment, WebResponse response) =>
        environment.CreateWebResourceResponse(response.Content, response.Status, response.Reason,
            response.Headers + "\n" + WebContentPolicy.SecurityHeaders);

    private void Post(Action action) => _ui.Post(static state => ((Action)state!)(), action);

    /// <summary>Hands a response to WebView2. Used only by the slot that won.</summary>
    private sealed class DeferralSink(
        CoreWebView2WebResourceRequestedEventArgs args,
        CoreWebView2Deferral deferral,
        CoreWebView2Environment environment) : IDeferralSink
    {
        public void SetResponse(WebResponse response) => args.Response = CreateResponse(environment, response);

        public void Complete() => deferral.Complete();
    }
}
