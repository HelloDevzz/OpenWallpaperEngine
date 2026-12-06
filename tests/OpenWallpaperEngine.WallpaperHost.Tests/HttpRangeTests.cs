using OpenWallpaperEngine.WallpaperHost.Web;
using Xunit;

namespace OpenWallpaperEngine.WallpaperHost.Tests;

public sealed class HttpRangeTests
{
    [Theory]
    [InlineData("bytes=0-9", 100, 0, 10)]
    [InlineData("bytes=10-19", 100, 10, 10)]
    [InlineData("bytes=90-", 100, 90, 10)]
    [InlineData("bytes=95-500", 100, 95, 5)]
    [InlineData("bytes=-5", 100, 95, 5)]
    [InlineData("bytes=-500", 100, 0, 100)]
    [InlineData("bytes=99-99", 100, 99, 1)]
    [InlineData("BYTES=0-0", 100, 0, 1)]
    [InlineData(" bytes= 3 - 4 ", 100, 3, 2)]
    public void Partial(string header, long length, long start, long count)
    {
        Assert.Equal(RangeKind.Partial, HttpRange.Parse(header, length, out var s, out var c));
        Assert.Equal((start, count), (s, c));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("items=0-9")]
    [InlineData("bytes=0-9,20-29")]
    [InlineData("bytes=9-0")]
    [InlineData("bytes=abc")]
    [InlineData("bytes=-")]
    [InlineData("bytes=1-x")]
    [InlineData("bytes=+1-5")]
    [InlineData("bytes=99999999999999999999-")]
    public void IgnoredHeadersMeanFullFile(string? header)
    {
        Assert.Equal(RangeKind.Full, HttpRange.Parse(header, 100, out var start, out var count));
        Assert.Equal((0L, 100L), (start, count));
    }

    [Theory]
    [InlineData("bytes=100-", 100)]
    [InlineData("bytes=500-600", 100)]
    [InlineData("bytes=-0", 100)]
    [InlineData("bytes=0-", 0)]
    [InlineData("bytes=-5", 0)]
    public void Unsatisfiable(string header, long length) =>
        Assert.Equal(RangeKind.Unsatisfiable, HttpRange.Parse(header, length, out _, out _));

    private const long Mib = 1024 * 1024;
    private const long MaxFull = 32 * Mib;
    private const long MaxChunk = 2 * Mib;

    [Theory]
    [InlineData(null, 32 * Mib)]            // Exactly at the limit: still sent whole.
    [InlineData(null, 100)]
    [InlineData("bytes=0-9,20-29", 32 * Mib)] // Ignored ranges count as whole-file requests.
    public void Limited_WholeFileUpToTheLimitIsSentWhole(string? header, long length)
    {
        Assert.Equal(RangeKind.Full, HttpRange.Parse(header, length, MaxFull, MaxChunk, out var start, out var count));
        Assert.Equal((0L, length), (start, count));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bytes=abc")]
    [InlineData("bytes=0-9,20-29")]
    [InlineData("items=0-")]
    public void Limited_WholeFileOverTheLimitIsTooLarge(string? header)
    {
        Assert.Equal(RangeKind.TooLarge, HttpRange.Parse(header, 32 * Mib + 1, MaxFull, MaxChunk, out _, out _));
        Assert.Equal(RangeKind.TooLarge, HttpRange.Parse(header, 512 * Mib, MaxFull, MaxChunk, out _, out _));
    }

    [Theory]
    [InlineData("bytes=0-", 512 * Mib, 0, 2 * Mib)]                         // Open-ended: first chunk only.
    [InlineData("bytes=100-", 512 * Mib, 100, 2 * Mib)]
    [InlineData("bytes=0-9", 512 * Mib, 0, 10)]                             // Short ranges are untouched.
    [InlineData("bytes=0-2097151", 512 * Mib, 0, 2 * Mib)]                  // Exactly one chunk.
    [InlineData("bytes=0-2097152", 512 * Mib, 0, 2 * Mib)]                  // One byte over.
    [InlineData("bytes=-5000000", 512 * Mib, 512 * Mib - 5000000, 2 * Mib)] // Suffix: starts where asked, cut short.
    [InlineData("bytes=536870000-", 512 * Mib, 536870000, 912)]             // Tail shorter than a chunk.
    [InlineData("bytes=0-", 100, 0, 100)]
    public void Limited_PartialRangesAreCutToOneChunk(string header, long length, long start, long count)
    {
        Assert.Equal(RangeKind.Partial, HttpRange.Parse(header, length, MaxFull, MaxChunk, out var s, out var c));
        Assert.Equal((start, count), (s, c));
        Assert.True(s + c <= length);
    }

    [Fact]
    public void Limited_UnsatisfiableStaysUnsatisfiable() =>
        Assert.Equal(RangeKind.Unsatisfiable, HttpRange.Parse("bytes=600000000-", 512 * Mib, MaxFull, MaxChunk, out _, out _));
}
