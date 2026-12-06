namespace OpenWallpaperEngine.WallpaperHost.Web;

/// <summary>
/// Read-only view of a byte range of a file, handed to WebView2 as a response body. Owns the file handle.
/// </summary>
/// <remarks>
/// WebView2 may read from any thread and the SDK does not say when it releases the stream, so closing never
/// happens under an active read: <see cref="RequestClose"/> closes at once if no read is running, otherwise the
/// running read closes the file when it returns. Reads after a close request return 0 (end of stream).
/// Reading the whole body counts as a close request, because WebView2 can hold a finished stream for long.
/// </remarks>
internal sealed class ResponseStream : Stream
{
    private readonly FileStream _file;
    private readonly long _start;
    private readonly long _count;
    private readonly Action<ResponseStream>? _onClosed;
    private readonly Lock _sync = new();
    private long _position;
    private int _readers;
    private int _closeRequested;
    private int _closed;

    public ResponseStream(FileStream file, long start, long count, Action<ResponseStream>? onClosed = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        _file = file;
        _start = start;
        _count = count;
        _onClosed = onClosed;
        _file.Position = start;
    }

    /// <summary>True once the file handle is closed.</summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public override bool CanRead => !IsClosed;

    public override bool CanSeek => !IsClosed;

    public override bool CanWrite => false;

    public override long Length => _count;

    public override long Position
    {
        get => Volatile.Read(ref _position);
        set => Seek(value, SeekOrigin.Begin);
    }

    /// <summary>Asks to close the file; it closes now or when the running read returns.</summary>
    public void RequestClose()
    {
        Volatile.Write(ref _closeRequested, 1);
        if (Volatile.Read(ref _readers) == 0)
            CloseFile();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (!EnterRead())
            return 0;
        try
        {
            lock (_sync)
            {
                var remaining = _count - _position;
                if (remaining <= 0 || buffer.Length == 0)
                    return 0;
                var read = _file.Read(buffer[..(int)Math.Min(buffer.Length, remaining)]);
                _position += read;
                // WebView2 may hold a finished stream for a long time; release the file (and the stream slot) as
                // soon as the whole body has been read. ExitRead closes it once this read returns.
                if (_position >= _count || read == 0)
                    Volatile.Write(ref _closeRequested, 1);
                return read;
            }
        }
        finally
        {
            ExitRead();
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (!EnterRead())
            throw new ObjectDisposedException(nameof(ResponseStream));
        try
        {
            lock (_sync)
            {
                var target = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => _position + offset,
                    SeekOrigin.End => _count + offset,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin))
                };
                if (target < 0 || target > _count)
                    throw new IOException("Seek outside the response body.");
                _file.Position = _start + target;
                _position = target;
                return target;
            }
        }
        finally
        {
            ExitRead();
        }
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        // The consumer releasing the stream counts as a close request; never close under a running read.
        RequestClose();
        base.Dispose(disposing);
    }

    private bool EnterRead()
    {
        Interlocked.Increment(ref _readers);
        if (Volatile.Read(ref _closeRequested) == 0)
            return true;
        ExitRead();
        return false;
    }

    private void ExitRead()
    {
        if (Interlocked.Decrement(ref _readers) == 0 && Volatile.Read(ref _closeRequested) != 0)
            CloseFile();
    }

    private void CloseFile()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        _file.Dispose();
        _onClosed?.Invoke(this);
    }
}
