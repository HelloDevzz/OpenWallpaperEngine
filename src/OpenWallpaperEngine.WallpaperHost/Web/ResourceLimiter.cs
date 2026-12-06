namespace OpenWallpaperEngine.WallpaperHost.Web;

/// <summary>One set of counters: either one renderer's or the whole application's.</summary>
/// <remarks>
/// Full-response bytes change only under the global budget's <see cref="ByteSync"/>, so a reservation checks
/// and takes the renderer and global budgets in one step and concurrent requests cannot overcommit either.
/// </remarks>
internal sealed class ResourceBudget(int maxActive, int maxQueued, int maxStreams, long maxFullResponseBytes = long.MaxValue)
{
    private int _queued;
    private int _streams;
    private long _fullBytes;
    private long _peakFullBytes;
    private int _queueTimeouts;

    public SemaphoreSlim Active { get; } = new(maxActive, maxActive);

    public int Queued => Volatile.Read(ref _queued);

    public int OpenStreams => Volatile.Read(ref _streams);

    public int ActiveCount => maxActive - Active.CurrentCount;

    public long MaxFullResponseBytes => maxFullResponseBytes;

    /// <summary>Bytes of whole-file (200) bodies reserved and not yet released.</summary>
    public long FullResponseBytes => Interlocked.Read(ref _fullBytes);

    /// <summary>Highest <see cref="FullResponseBytes"/> ever reached; evidence for tests that the budget was never exceeded.</summary>
    public long PeakFullResponseBytes => Interlocked.Read(ref _peakFullBytes);

    /// <summary>Requests of this budget's limiter refused because a queue wait (slot or bytes) timed out.</summary>
    public int QueueTimeouts => Volatile.Read(ref _queueTimeouts);

    internal void CountQueueTimeout() => Interlocked.Increment(ref _queueTimeouts);

    /// <summary>Used on the global budget only: guards every budget's byte counter and the waiter list.</summary>
    internal Lock ByteSync { get; } = new();

    /// <summary>Used on the global budget only: requests waiting for full-response bytes, oldest first.</summary>
    internal LinkedList<ByteWaiter> ByteWaiters { get; } = [];

    public bool TryEnterQueue() => TryIncrement(ref _queued, maxQueued);

    public void ExitQueue() => Interlocked.Decrement(ref _queued);

    public bool TryAddStream() => TryIncrement(ref _streams, maxStreams);

    public void RemoveStream() => Interlocked.Decrement(ref _streams);

    /// <summary>Call under the global budget's <see cref="ByteSync"/>.</summary>
    internal bool FitsBytes(long bytes) => _fullBytes + bytes <= maxFullResponseBytes;

    /// <summary>Call under the global budget's <see cref="ByteSync"/>.</summary>
    internal void AddBytes(long bytes)
    {
        var now = Interlocked.Add(ref _fullBytes, bytes);
        if (now > _peakFullBytes)
            Interlocked.Exchange(ref _peakFullBytes, now);
    }

    private static bool TryIncrement(ref int counter, int max)
    {
        if (Interlocked.Increment(ref counter) <= max)
            return true;
        Interlocked.Decrement(ref counter);
        return false;
    }

    public static ResourceBudget ForRenderer(WebResourceLimits limits) =>
        new(limits.MaxActivePerRenderer, limits.MaxQueuedPerRenderer, limits.MaxOpenStreamsPerRenderer,
            limits.MaxFullResponseBytesPerRenderer);

    public static ResourceBudget Global(WebResourceLimits limits) =>
        new(limits.MaxActiveGlobal, limits.MaxQueuedGlobal, limits.MaxOpenStreamsGlobal, limits.MaxFullResponseBytesGlobal);
}

/// <summary>A request waiting in the global budget for full-response bytes.</summary>
internal sealed class ByteWaiter(ResourceBudget renderer, long bytes)
{
    public ResourceBudget Renderer { get; } = renderer;

    public long Bytes { get; } = bytes;

    /// <summary>Set under the global lock when the bytes were taken for this waiter.</summary>
    public TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>Result of asking for an I/O slot.</summary>
internal enum AcquireStatus
{
    Acquired,
    QueueFull,
    TimedOut,
    Cancelled
}

/// <summary>
/// Admits requests against a renderer budget and the global budget. Queue admission is atomic and
/// immediate; slots are always taken renderer-first then global, so two limiters cannot deadlock.
/// </summary>
internal sealed class ResourceLimiter(ResourceBudget renderer, ResourceBudget global, TimeSpan queueTimeout)
{
    /// <summary>Waits for an I/O slot. On <see cref="AcquireStatus.Acquired"/> the caller must call <see cref="Release"/>.</summary>
    public async Task<AcquireStatus> AcquireAsync(CancellationToken cancellationToken)
    {
        if (!renderer.TryEnterQueue())
            return AcquireStatus.QueueFull;
        if (!global.TryEnterQueue())
        {
            renderer.ExitQueue();
            return AcquireStatus.QueueFull;
        }

        var haveRenderer = false;
        var haveGlobal = false;
        try
        {
            var deadline = Environment.TickCount64 + (long)queueTimeout.TotalMilliseconds;
            haveRenderer = await renderer.Active.WaitAsync(queueTimeout, cancellationToken).ConfigureAwait(false);
            if (!haveRenderer)
            {
                renderer.CountQueueTimeout();
                return AcquireStatus.TimedOut;
            }
            var remaining = Math.Max(0, deadline - Environment.TickCount64);
            haveGlobal = await global.Active.WaitAsync(TimeSpan.FromMilliseconds(remaining), cancellationToken)
                .ConfigureAwait(false);
            if (haveGlobal)
                return AcquireStatus.Acquired;
            renderer.CountQueueTimeout();
            return AcquireStatus.TimedOut;
        }
        catch (OperationCanceledException)
        {
            return AcquireStatus.Cancelled;
        }
        finally
        {
            renderer.ExitQueue();
            global.ExitQueue();
            if (haveRenderer && !haveGlobal)
                renderer.Active.Release();
        }
    }

    /// <summary>Returns a slot taken by a successful <see cref="AcquireAsync"/>.</summary>
    public void Release()
    {
        global.Active.Release();
        renderer.Active.Release();
    }

    /// <summary>Reserves an open-stream slot in both budgets, or returns false without reserving anything.</summary>
    public bool TryAddStream()
    {
        if (!renderer.TryAddStream())
            return false;
        if (global.TryAddStream())
            return true;
        renderer.RemoveStream();
        return false;
    }

    /// <summary>Returns a slot taken by <see cref="TryAddStream"/>.</summary>
    public void RemoveStream()
    {
        global.RemoveStream();
        renderer.RemoveStream();
    }

    /// <summary>
    /// Reserves <paramref name="bytes"/> of full-response budget in both budgets at once, waiting in the request
    /// queue up to the queue timeout. On <see cref="AcquireStatus.Acquired"/> the caller must call <see cref="ReleaseBytes"/>.
    /// </summary>
    /// <remarks>
    /// A waiter is granted as soon as both budgets have room, in arrival order among those that fit. A large
    /// request can therefore be overtaken by smaller ones; the queue timeout bounds how long it waits.
    /// </remarks>
    public async Task<AcquireStatus> ReserveBytesAsync(long bytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        if (!renderer.TryEnterQueue())
            return AcquireStatus.QueueFull;
        if (!global.TryEnterQueue())
        {
            renderer.ExitQueue();
            return AcquireStatus.QueueFull;
        }

        try
        {
            ByteWaiter waiter;
            LinkedListNode<ByteWaiter> node;
            lock (global.ByteSync)
            {
                if (renderer.FitsBytes(bytes) && global.FitsBytes(bytes))
                {
                    renderer.AddBytes(bytes);
                    global.AddBytes(bytes);
                    return AcquireStatus.Acquired;
                }

                waiter = new ByteWaiter(renderer, bytes);
                node = global.ByteWaiters.AddLast(waiter);
            }

            AcquireStatus failure;
            try
            {
                await waiter.Granted.Task.WaitAsync(queueTimeout, cancellationToken).ConfigureAwait(false);
                return AcquireStatus.Acquired;
            }
            catch (TimeoutException)
            {
                failure = AcquireStatus.TimedOut;
                renderer.CountQueueTimeout();
            }
            catch (OperationCanceledException)
            {
                failure = AcquireStatus.Cancelled;
            }

            lock (global.ByteSync)
            {
                if (!waiter.Granted.Task.IsCompleted)
                {
                    global.ByteWaiters.Remove(node);
                    return failure;
                }
            }

            // Granted while timing out or being cancelled: the caller will not use the bytes, so give them back.
            ReleaseBytes(bytes);
            return failure;
        }
        finally
        {
            renderer.ExitQueue();
            global.ExitQueue();
        }
    }

    /// <summary>Returns bytes taken by a successful <see cref="ReserveBytesAsync"/> and admits waiters that now fit.</summary>
    public void ReleaseBytes(long bytes)
    {
        lock (global.ByteSync)
        {
            renderer.AddBytes(-bytes);
            global.AddBytes(-bytes);
            for (var node = global.ByteWaiters.First; node is not null;)
            {
                var next = node.Next;
                var waiter = node.Value;
                if (waiter.Renderer.FitsBytes(waiter.Bytes) && global.FitsBytes(waiter.Bytes))
                {
                    waiter.Renderer.AddBytes(waiter.Bytes);
                    global.AddBytes(waiter.Bytes);
                    global.ByteWaiters.Remove(node);
                    waiter.Granted.SetResult();
                }

                node = next;
            }
        }
    }
}
