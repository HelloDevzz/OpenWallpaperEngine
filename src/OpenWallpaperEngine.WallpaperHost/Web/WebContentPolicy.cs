using System.Security.Cryptography;
using System.Text;

namespace OpenWallpaperEngine.WallpaperHost.Web;

/// <summary>Outcome of mapping a request URI to a file inside a wallpaper package.</summary>
internal enum RequestPathStatus
{
    /// <summary>The URI names a file path inside the package origin.</summary>
    Ok,
    /// <summary>Not this package's origin (other scheme, host, port or user info): refuse, never fetch.</summary>
    ForeignOrigin,
    /// <summary>Same origin but the path is malformed or unsafe.</summary>
    BadPath,
    /// <summary>The URI is longer than allowed.</summary>
    TooLong
}

/// <summary>
/// Pure decisions about what a web wallpaper may load. No WebView2 types, so it is unit-testable; the final
/// file-system check is still <c>WallpaperLibraryService.ResolveEntryPath</c> on every request.
/// </summary>
internal static class WebContentPolicy
{
    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".txt"] = "text/plain; charset=utf-8",
        [".vtt"] = "text/vtt; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".ico"] = "image/x-icon",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".mp3"] = "audio/mpeg",
        [".ogg"] = "audio/ogg",
        [".wav"] = "audio/wav",
        [".wasm"] = "application/wasm"
    };

    /// <summary>
    /// Content-Security-Policy sent with every response. It limits where the page can load from and send to
    /// (only its own origin) and forbids every kind of worker. It is not an XSS defence: inline script and
    /// eval stay allowed because wallpapers use them, so script injected into a package page runs.
    /// </summary>
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self' 'unsafe-inline' 'unsafe-eval' 'wasm-unsafe-eval'; " +
        "style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; media-src 'self' data: blob:; " +
        "font-src 'self' data:; connect-src 'self'; frame-src 'self'; child-src 'self'; worker-src 'none'; " +
        "object-src 'none'; base-uri 'self'; form-action 'none'; manifest-src 'none'";

    /// <summary>Headers appended to every response the host creates, error responses included.</summary>
    public const string SecurityHeaders =
        "Content-Security-Policy: " + ContentSecurityPolicy + "\nReferrer-Policy: no-referrer";

    /// <summary>
    /// Host name of a package's origin: derived from a hash of the id (case-insensitive, like duplicate-id
    /// detection) so the untrusted id never appears in a URL, and each package gets its own origin.
    /// Uses the RFC 6761 reserved <c>.invalid</c> TLD, which never resolves to a real site.
    /// </summary>
    public static string GetHostName(string wallpaperId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wallpaperId);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(wallpaperId.ToLowerInvariant()));
        return $"w-{Convert.ToHexStringLower(hash.AsSpan(0, 16))}.invalid";
    }

    /// <summary>The URI of <paramref name="entryPath"/> on the package origin.</summary>
    /// <exception cref="ArgumentException">The entry is not inside the package folder.</exception>
    public static Uri GetEntryUri(string hostName, string packageFolder, string entryPath)
    {
        var relative = Path.GetRelativePath(packageFolder, entryPath);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar))
            throw new ArgumentException("The entry is not inside the package folder.", nameof(entryPath));

        var segments = relative.Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString);
        return new Uri($"https://{hostName}/{string.Join('/', segments)}");
    }

    /// <summary>True for https URIs on exactly this package origin (default port, no user info).</summary>
    public static bool IsPackageUri(string? uri, string hostName) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && IsPackageUri(parsed, hostName);

    private static bool IsPackageUri(Uri uri, string hostName) =>
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 &&
        string.Equals(uri.IdnHost, hostName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Maps a request URI to a package-relative path (with <see cref="Path.DirectorySeparatorChar"/>).
    /// Each segment is decoded once and must be a plain file or folder name.
    /// </summary>
    public static RequestPathStatus TryGetRelativePath(
        string? uri, string hostName, int maxUriLength, int maxDepth, out string relativePath)
    {
        relativePath = "";
        if (uri is null || uri.Length > maxUriLength)
            return uri is null ? RequestPathStatus.ForeignOrigin : RequestPathStatus.TooLong;
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !IsPackageUri(parsed, hostName))
            return RequestPathStatus.ForeignOrigin;

        var raw = parsed.AbsolutePath.Split('/');
        // AbsolutePath starts with "/", so raw[0] is always empty.
        if (raw.Length < 2 || raw.Length - 1 > maxDepth)
            return RequestPathStatus.BadPath;

        var segments = new string[raw.Length - 1];
        for (var i = 1; i < raw.Length; i++)
        {
            var segment = Uri.UnescapeDataString(raw[i]);
            if (!IsPlainName(segment))
                return RequestPathStatus.BadPath;
            segments[i - 1] = segment;
        }

        relativePath = string.Join(Path.DirectorySeparatorChar, segments);
        return RequestPathStatus.Ok;
    }

    /// <summary>MIME type for a file name; unknown extensions are served as opaque bytes.</summary>
    public static string GetContentType(string path) =>
        ContentTypes.TryGetValue(Path.GetExtension(path), out var type) ? type : "application/octet-stream";

    private static bool IsPlainName(string segment)
    {
        if (segment.Length == 0 || segment is "." or "..")
            return false;
        foreach (var c in segment)
        {
            if (c is '/' or '\\' or ':' || char.IsControl(c))
                return false;
        }

        return true;
    }
}
