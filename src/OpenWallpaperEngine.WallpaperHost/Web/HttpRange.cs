using System.Globalization;

namespace OpenWallpaperEngine.WallpaperHost.Web;

/// <summary>How a <c>Range</c> request header applies to a file.</summary>
internal enum RangeKind
{
    /// <summary>No usable range: send the whole file with 200. Covers absent, malformed and multi-range headers.</summary>
    Full,
    /// <summary>One satisfiable range: send 206 with Content-Range.</summary>
    Partial,
    /// <summary>Range cannot be satisfied: send 416 with <c>Content-Range: bytes */length</c>.</summary>
    Unsatisfiable,
    /// <summary>No usable range and the file is over the whole-response limit: send 413.</summary>
    TooLarge
}

/// <summary>Single byte-range parsing per RFC 9110 §14. Multiple ranges are ignored (allowed by the RFC).</summary>
internal static class HttpRange
{
    /// <summary>
    /// Parses <paramref name="header"/> and applies the size limits: a whole file over <paramref name="maxFull"/>
    /// becomes <see cref="RangeKind.TooLarge"/>, and a partial range is cut to at most <paramref name="maxChunk"/>
    /// bytes from its start.
    /// </summary>
    public static RangeKind Parse(string? header, long length, long maxFull, long maxChunk, out long start, out long count)
    {
        var kind = Parse(header, length, out start, out count);
        if (kind == RangeKind.Full && length > maxFull)
            return RangeKind.TooLarge;
        if (kind == RangeKind.Partial)
            count = Math.Min(count, maxChunk);
        return kind;
    }

    /// <summary>Parses <paramref name="header"/> for a resource of <paramref name="length"/> bytes.</summary>
    public static RangeKind Parse(string? header, long length, out long start, out long count)
    {
        start = 0;
        count = length;
        if (string.IsNullOrWhiteSpace(header))
            return RangeKind.Full;

        var value = header.Trim();
        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return RangeKind.Full;
        var spec = value["bytes=".Length..].Trim();
        if (spec.Contains(','))
            return RangeKind.Full;

        var dash = spec.IndexOf('-');
        if (dash < 0)
            return RangeKind.Full;
        var first = spec[..dash].Trim();
        var last = spec[(dash + 1)..].Trim();

        if (first.Length == 0)
        {
            // Suffix range: the final N bytes.
            if (!TryParse(last, out var suffix))
                return RangeKind.Full;
            if (suffix == 0 || length == 0)
                return RangeKind.Unsatisfiable;
            count = Math.Min(suffix, length);
            start = length - count;
            return RangeKind.Partial;
        }

        if (!TryParse(first, out var from))
            return RangeKind.Full;
        long to;
        if (last.Length == 0)
            to = length - 1;
        else if (!TryParse(last, out to) || to < from)
            return RangeKind.Full;

        if (from >= length)
            return RangeKind.Unsatisfiable;
        to = Math.Min(to, length - 1);
        start = from;
        count = to - from + 1;
        return RangeKind.Partial;
    }

    private static bool TryParse(string digits, out long value)
    {
        value = 0;
        return digits.Length > 0 &&
               digits.All(char.IsAsciiDigit) &&
               long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
