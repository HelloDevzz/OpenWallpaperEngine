namespace OpenWallpaperEngine.WallpaperHost.Web;

/// <summary>
/// Bounds on the work wallpapers can cause in the host process while it serves package files. Each limit has
/// a per-renderer and an application-wide value; requests over a limit are refused at once (no unbounded queue).
/// </summary>
/// <remarks>
/// Defaults are estimates, not measurements: page loads of a few hundred files, media using one or two
/// streams, and a global value about twice the per-renderer one so a single wallpaper can use at most half.
/// </remarks>
public sealed record WebResourceLimits
{
    /// <summary>Default limits.</summary>
    public static WebResourceLimits Default { get; } = new();

    /// <summary>File opens and checks running at once for one renderer.</summary>
    public int MaxActivePerRenderer { get; init; } = 16;

    /// <summary>File opens and checks running at once in the whole application.</summary>
    public int MaxActiveGlobal { get; init; } = 32;

    /// <summary>Requests waiting for a slot in one renderer; more are refused with 503.</summary>
    public int MaxQueuedPerRenderer { get; init; } = 64;

    /// <summary>Requests waiting for a slot in the whole application; more are refused with 503.</summary>
    public int MaxQueuedGlobal { get; init; } = 128;

    /// <summary>Response streams open at once for one renderer; more are refused with 503.</summary>
    public int MaxOpenStreamsPerRenderer { get; init; } = 64;

    /// <summary>Response streams open at once in the whole application; more are refused with 503.</summary>
    public int MaxOpenStreamsGlobal { get; init; } = 256;

    /// <summary>Longest a request may wait for a slot before it is refused with 503.</summary>
    public TimeSpan QueueTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Longest from request to response (not counting reading the body) before 504.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Longest request URI accepted; longer ones get 414.</summary>
    public int MaxUriLength { get; init; } = 2048;

    /// <summary>Most path segments in a request; deeper paths are refused.</summary>
    public int MaxPathDepth { get; init; } = 32;

    /// <summary>
    /// Largest file sent whole (200) to a request without a usable <c>Range</c>; larger files get 413 and
    /// must be read with Range requests. Default 32 MiB.
    /// </summary>
    /// <remarks>
    /// Measured on WebView2 Runtime 158: one 512 MiB body served through <c>WebResourceRequested</c> grew host
    /// private memory by about 1.2 GB and stalled the UI thread for about 3.7 s, although our stream does not buffer.
    /// </remarks>
    public long MaxFullResponseBytes { get; init; } = 32L * 1024 * 1024;

    /// <summary>
    /// Whole-file (200) body bytes one renderer may be sending at once. Default 32 MiB.
    /// </summary>
    /// <remarks>
    /// Bodies up to <see cref="MaxUnbudgetedFullResponseBytes"/> do not count. A larger body reserves its size
    /// before the file is opened and returns it when its stream closes; while the budget is full the request
    /// waits in the queue for up to <see cref="QueueTimeout"/>, then gets 503.
    /// </remarks>
    public long MaxFullResponseBytesPerRenderer { get; init; } = 32L * 1024 * 1024;

    /// <summary>Whole-file (200) body bytes all renderers may be sending at once. Default 32 MiB: one 32 MiB body at a time (M3.1 benchmark).</summary>
    public long MaxFullResponseBytesGlobal { get; init; } = 32L * 1024 * 1024;

    /// <summary>Whole-file bodies up to this size skip the full-response byte budget. Default 2 MiB.</summary>
    public long MaxUnbudgetedFullResponseBytes { get; init; } = 2L * 1024 * 1024;

    /// <summary>
    /// Most bytes in one 206 response. A longer range is answered with its first part and a matching
    /// <c>Content-Range</c>; media elements then request the rest. Default 2 MiB.
    /// </summary>
    public long MaxRangeChunkBytes { get; init; } = 2L * 1024 * 1024;

    /// <summary>Throws if any value is not positive or a per-renderer value exceeds its global value.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A value is out of range.</exception>
    public void Validate()
    {
        Positive(MaxActivePerRenderer, nameof(MaxActivePerRenderer));
        Positive(MaxActiveGlobal, nameof(MaxActiveGlobal));
        Positive(MaxQueuedPerRenderer, nameof(MaxQueuedPerRenderer));
        Positive(MaxQueuedGlobal, nameof(MaxQueuedGlobal));
        Positive(MaxOpenStreamsPerRenderer, nameof(MaxOpenStreamsPerRenderer));
        Positive(MaxOpenStreamsGlobal, nameof(MaxOpenStreamsGlobal));
        Positive(MaxUriLength, nameof(MaxUriLength));
        Positive(MaxPathDepth, nameof(MaxPathDepth));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxFullResponseBytes, nameof(MaxFullResponseBytes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxRangeChunkBytes, nameof(MaxRangeChunkBytes));
        ArgumentOutOfRangeException.ThrowIfNegative(MaxUnbudgetedFullResponseBytes, nameof(MaxUnbudgetedFullResponseBytes));
        // Any file that may be sent whole must fit the budgets, or it could never be admitted.
        if (MaxFullResponseBytesPerRenderer < MaxFullResponseBytes)
            throw new ArgumentOutOfRangeException(nameof(MaxFullResponseBytesPerRenderer), "Must be at least MaxFullResponseBytes.");
        if (MaxFullResponseBytesGlobal < MaxFullResponseBytesPerRenderer)
            throw new ArgumentOutOfRangeException(nameof(MaxFullResponseBytesGlobal), "A per-renderer limit cannot exceed its global limit.");
        if (QueueTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(QueueTimeout));
        if (RequestTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RequestTimeout));
        NotAbove(MaxActivePerRenderer, MaxActiveGlobal, nameof(MaxActivePerRenderer));
        NotAbove(MaxQueuedPerRenderer, MaxQueuedGlobal, nameof(MaxQueuedPerRenderer));
        NotAbove(MaxOpenStreamsPerRenderer, MaxOpenStreamsGlobal, nameof(MaxOpenStreamsPerRenderer));
    }

    private static void Positive(int value, string name) => ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, name);

    private static void NotAbove(int perRenderer, int global, string name)
    {
        if (perRenderer > global)
            throw new ArgumentOutOfRangeException(name, "A per-renderer limit cannot exceed its global limit.");
    }
}
