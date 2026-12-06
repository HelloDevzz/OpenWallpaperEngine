using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace OpenWallpaperEngine.WallpaperHost.Tests.Support;

/// <summary>
/// Writes a WebM (Matroska) file from encoded VP8 key frames, repeating them to reach the wanted length.
/// Cues come before the clusters, one cluster per second, so the file is seekable without a scan.
/// Every element uses 8-byte sizes so the layout can be computed before writing.
/// </summary>
internal static class WebmWriter
{
    private const int UintElement = 1 + 8 + 8;         // 1-byte id, 8-byte size, 8-byte value.
    private const int CuePointSize = 1 + 8 + UintElement + (1 + 8 + 2 * UintElement);

    public static void Write(string path, IReadOnlyList<byte[]> keyFrames, int width, int height, int fps, int totalFrames)
    {
        var clusterCount = (totalFrames + fps - 1) / fps;
        var head = new MemoryStream();
        Master(head, 0x1549A966, info =>
        {
            Uint(info, 0x2AD7B1, 1_000_000); // Timestamps in milliseconds.
            Float(info, 0x4489, totalFrames * 1000.0 / fps);
            Text(info, 0x4D80, "OpenWallpaperEngine tests");
            Text(info, 0x5741, "OpenWallpaperEngine tests");
        });
        Master(head, 0x1654AE6B, tracks => Master(tracks, 0xAE, track =>
        {
            Uint(track, 0xD7, 1);
            Uint(track, 0x73C5, 1);
            Uint(track, 0x83, 1); // Video.
            Text(track, 0x86, "V_VP8");
            Master(track, 0xE0, video =>
            {
                Uint(video, 0xB0, (ulong)width);
                Uint(video, 0xBA, (ulong)height);
            });
        }));

        var clusterSizes = new long[clusterCount];
        for (var c = 0; c < clusterCount; c++)
        {
            long body = UintElement;
            for (var f = c * fps; f < Math.Min(totalFrames, (c + 1) * fps); f++)
                body += 1 + 8 + 4 + keyFrames[f % keyFrames.Count].Length;
            clusterSizes[c] = 4 + 8 + body;
        }

        var cuesSize = 4 + 8 + (long)CuePointSize * clusterCount;
        var segmentSize = head.Length + cuesSize + clusterSizes.Sum();

        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        Master(file, 0x1A45DFA3, ebml =>
        {
            Uint(ebml, 0x4286, 1);
            Uint(ebml, 0x42F7, 1);
            Uint(ebml, 0x42F2, 4);
            Uint(ebml, 0x42F3, 8);
            Text(ebml, 0x4282, "webm");
            Uint(ebml, 0x4287, 2);
            Uint(ebml, 0x4285, 2);
        });
        Id(file, 0x18538067);
        Size(file, segmentSize);
        head.Position = 0;
        head.CopyTo(file);

        Id(file, 0x1C53BB6B);
        Size(file, cuesSize - 12);
        var position = head.Length + cuesSize; // Cluster positions are relative to the segment's data.
        for (var c = 0; c < clusterCount; c++)
        {
            Id(file, 0xBB);
            Size(file, CuePointSize - 9);
            Uint(file, 0xB3, (ulong)ClusterTime(c));
            Id(file, 0xB7);
            Size(file, 2 * UintElement);
            Uint(file, 0xF7, 1);
            Uint(file, 0xF1, (ulong)position);
            position += clusterSizes[c];
        }

        var block = new byte[4];
        for (var c = 0; c < clusterCount; c++)
        {
            Id(file, 0x1F43B675);
            Size(file, clusterSizes[c] - 12);
            var clusterTime = ClusterTime(c);
            Uint(file, 0xE7, (ulong)clusterTime);
            for (var f = c * fps; f < Math.Min(totalFrames, (c + 1) * fps); f++)
            {
                var frame = keyFrames[f % keyFrames.Count];
                Id(file, 0xA3);
                Size(file, 4 + frame.Length);
                block[0] = 0x81; // Track 1.
                BinaryPrimitives.WriteInt16BigEndian(block.AsSpan(1), (short)(f * 1000L / fps - clusterTime));
                block[3] = 0x80; // Key frame.
                file.Write(block);
                file.Write(frame);
            }
        }
    }

    private static long ClusterTime(int cluster) => cluster * 1000L; // One cluster per second.

    private static void Master(Stream output, uint id, Action<Stream> children)
    {
        var body = new MemoryStream();
        children(body);
        Id(output, id);
        Size(output, body.Length);
        body.Position = 0;
        body.CopyTo(output);
    }

    private static void Uint(Stream output, uint id, ulong value)
    {
        Id(output, id);
        Size(output, 8);
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        output.Write(bytes);
    }

    private static void Float(Stream output, uint id, double value)
    {
        Id(output, id);
        Size(output, 8);
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(bytes, value);
        output.Write(bytes);
    }

    private static void Text(Stream output, uint id, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        Id(output, id);
        Size(output, bytes.Length);
        output.Write(bytes);
    }

    private static void Id(Stream output, uint id)
    {
        var length = id > 0xFFFFFF ? 4 : id > 0xFFFF ? 3 : id > 0xFF ? 2 : 1;
        for (var i = length - 1; i >= 0; i--)
            output.WriteByte((byte)(id >> (8 * i)));
    }

    private static void Size(Stream output, long size)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, size);
        bytes[0] = 0x01; // 8-byte EBML size marker; sizes here are far below 2^56.
        output.Write(bytes);
    }
}

/// <summary>Samples the test process's private memory and how long the host UI thread takes to answer.</summary>
internal sealed class HostMonitor : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _sampler;
    private long _peak;
    private long _worstLatencyTicks;

    private HostMonitor(StaHost host)
    {
        Baseline = PrivateBytes();
        _peak = Baseline;
        _sampler = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                var watch = Stopwatch.StartNew();
                await host.Run(() => 0);
                var ticks = watch.Elapsed.Ticks;
                if (ticks > Interlocked.Read(ref _worstLatencyTicks))
                    Interlocked.Exchange(ref _worstLatencyTicks, ticks);
                var now = PrivateBytes();
                if (now > Interlocked.Read(ref _peak))
                    Interlocked.Exchange(ref _peak, now);
                await Task.Delay(25);
            }
        });
    }

    public long Baseline { get; }

    public long Peak => Interlocked.Read(ref _peak);

    public TimeSpan WorstUiLatency => TimeSpan.FromTicks(Interlocked.Read(ref _worstLatencyTicks));

    public double PeakGrowthMb => (Peak - Baseline) / (1024.0 * 1024);

    public static HostMonitor Start(StaHost host) => new(host);

    public static long PrivateBytes()
    {
        using var process = Process.GetCurrentProcess();
        return process.PrivateMemorySize64;
    }

    public static double Mb(long bytes) => bytes / (1024.0 * 1024);

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        await _sampler;
    }

    public string Describe(string label) =>
        $"{label}: private before={Mb(Baseline):F1} MB peak={Mb(Peak):F1} MB (+{PeakGrowthMb:F1}) " +
        $"worst UI latency={WorstUiLatency.TotalMilliseconds:F0} ms";

    public async ValueTask DisposeAsync()
    {
        if (!_stop.IsCancellationRequested)
            await StopAsync();
        _stop.Dispose();
    }
}

/// <summary>Thread-safe record of the responses a renderer's server produced.</summary>
internal sealed class ResponseLog
{
    private readonly List<Entry> _entries = [];

    public sealed record Entry(string Path, string? Range, int Status, long? BodyLength, string Headers);

    public void Attach(OpenWallpaperEngine.WallpaperHost.Web.WebResourceServer server) =>
        server.Responded = (path, range, response) =>
        {
            lock (_entries)
                _entries.Add(new Entry(path, range, response.Status, response.Content?.Length, response.Headers));
        };

    public Entry[] For(string path)
    {
        lock (_entries)
            return _entries.Where(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    /// <summary>The start offset from the response's Content-Range, or -1.</summary>
    public static long StartOf(Entry entry)
    {
        const string marker = "Content-Range: bytes ";
        var at = entry.Headers.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
            return -1;
        var rest = entry.Headers[(at + marker.Length)..];
        var dash = rest.IndexOf('-');
        return dash > 0 && long.TryParse(rest[..dash], out var start) ? start : -1;
    }
}
