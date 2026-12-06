namespace OpenWallpaperEngine.WallpaperHost.Web;

/// <summary>A response to hand to WebView2. A null <see cref="Content"/> means an empty body.</summary>
internal sealed record WebResponse(int Status, string Reason, string Headers, ResponseStream? Content = null)
{
    public static WebResponse Error(int status, string reason) =>
        new(status, reason, "Content-Length: 0\nCache-Control: no-store\nX-Content-Type-Options: nosniff");
}

/// <summary>Where a finished request goes. The WebView2 implementation sets <c>args.Response</c> and completes the deferral.</summary>
internal interface IDeferralSink
{
    void SetResponse(WebResponse response);

    void Complete();
}

/// <summary>Request lifecycle: Pending → Completed or Pending → Cancelled, exactly once.</summary>
internal enum RequestState
{
    Pending = 0,
    Completed = 1,
    Cancelled = 2
}

/// <summary>
/// One intercepted request. Whoever wins the atomic Pending transition is the only caller that touches the
/// deferral: it sets the response and then completes, even if setting the response throws. Losers do nothing,
/// so a late I/O result, a timeout and disposal can race without double completion.
/// </summary>
/// <remarks>Call <see cref="TryComplete"/> and <see cref="TryCancel"/> on the WebView2 UI thread.</remarks>
internal sealed class RequestSlot(IDeferralSink sink)
{
    private int _state;

    public RequestState State => (RequestState)Volatile.Read(ref _state);

    /// <summary>Error thrown while setting the response or completing, if any. Recorded, never rethrown.</summary>
    public Exception? SinkError { get; private set; }

    /// <summary>Finishes with a real response. False if the request already finished; the caller still owns the content.</summary>
    public bool TryComplete(WebResponse response) => TryFinish(RequestState.Completed, response);

    /// <summary>Finishes with an error response (503, 504…). False if the request already finished.</summary>
    public bool TryCancel(WebResponse response) => TryFinish(RequestState.Cancelled, response);

    private bool TryFinish(RequestState target, WebResponse response)
    {
        if (Interlocked.CompareExchange(ref _state, (int)target, (int)RequestState.Pending) != (int)RequestState.Pending)
            return false;

        try
        {
            // A response must be set before completing: completing without one lets the request reach the network.
            sink.SetResponse(response);
        }
        catch (Exception ex)
        {
            SinkError = ex;
        }
        finally
        {
            try
            {
                sink.Complete();
            }
            catch (Exception ex)
            {
                SinkError ??= ex;
            }
        }

        return true;
    }
}
