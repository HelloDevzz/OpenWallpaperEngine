using OpenWallpaperEngine.WallpaperHost.Web;
using Xunit;

namespace OpenWallpaperEngine.WallpaperHost.Tests;

public sealed class WebContentPolicyTests
{
    private const string Host = "w-0123456789abcdef0123456789abcdef.invalid";
    private const int MaxUri = 2048;
    private const int MaxDepth = 32;

    [Fact]
    public void Csp_AllowsOnlyTheOwnOriginForNetworkAndForbidsWorkers()
    {
        var directives = WebContentPolicy.ContentSecurityPolicy.Split(';', StringSplitOptions.TrimEntries)
            .ToDictionary(d => d.Split(' ')[0], d => d.Split(' ')[1..]);

        Assert.Equal(["'none'"], directives["worker-src"]);
        Assert.Equal(["'none'"], directives["object-src"]);
        Assert.Equal(["'none'"], directives["form-action"]);
        Assert.Equal(["'self'"], directives["default-src"]);
        Assert.Equal(["'self'"], directives["connect-src"]);
        Assert.Equal(["'self'"], directives["frame-src"]);
        // Only the own origin, inline data and blobs: no scheme, host or wildcard source anywhere.
        var allowed = new[] { "'self'", "'none'", "'unsafe-inline'", "'unsafe-eval'", "'wasm-unsafe-eval'", "data:", "blob:" };
        Assert.All(directives.Values.SelectMany(v => v), source => Assert.Contains(source, allowed));
        Assert.StartsWith("Content-Security-Policy: " + WebContentPolicy.ContentSecurityPolicy + "\n", WebContentPolicy.SecurityHeaders);
        Assert.Contains("Referrer-Policy: no-referrer", WebContentPolicy.SecurityHeaders);
        Assert.DoesNotContain('\r', WebContentPolicy.SecurityHeaders);
    }

    [Fact]
    public void HostName_IsStableCaseInsensitiveAndHidesId()
    {
        var a = WebContentPolicy.GetHostName("My-Wallpaper");

        Assert.Equal(a, WebContentPolicy.GetHostName("my-wallpaper"));
        Assert.Matches("^w-[0-9a-f]{32}\\.invalid$", a);
        Assert.DoesNotContain("wallpaper", a, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(a, WebContentPolicy.GetHostName("other"));
        Assert.Throws<ArgumentException>(() => WebContentPolicy.GetHostName(" "));
    }

    [Fact]
    public void EntryUri_EscapesSegmentsAndRejectsOutsideEntries()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pkg");

        var uri = WebContentPolicy.GetEntryUri(Host, folder, Path.Combine(folder, "sub dir", "a#b.html"));

        Assert.Equal($"https://{Host}/sub%20dir/a%23b.html", uri.AbsoluteUri);
        Assert.Throws<ArgumentException>(() =>
            WebContentPolicy.GetEntryUri(Host, folder, Path.Combine(Path.GetTempPath(), "other", "x.html")));
    }

    [Theory]
    [InlineData("https://" + Host + "/index.html", "index.html")]
    [InlineData("https://W-0123456789ABCDEF0123456789ABCDEF.INVALID/index.html", "index.html")]
    [InlineData("https://" + Host + "/sub/a%20b.png?x=1#frag", "sub\\a b.png")]
    [InlineData("https://" + Host + "/a/../b.js", "b.js")]
    [InlineData("https://" + Host + ":443/index.html", "index.html")]
    public void RelativePath_AcceptsPackagePaths(string uri, string expected)
    {
        Assert.Equal(RequestPathStatus.Ok, WebContentPolicy.TryGetRelativePath(uri, Host, MaxUri, MaxDepth, out var path));
        Assert.Equal(expected, path);
    }

    [Theory]
    [InlineData("http://" + Host + "/index.html")]
    [InlineData("https://" + Host + ":8443/index.html")]
    [InlineData("https://user:pw@" + Host + "/index.html")]
    [InlineData("https://example.com/index.html")]
    [InlineData("https://" + Host + ".evil.com/index.html")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("not a uri")]
    [InlineData(null)]
    public void RelativePath_RefusesOtherOrigins(string? uri)
    {
        Assert.Equal(RequestPathStatus.ForeignOrigin, WebContentPolicy.TryGetRelativePath(uri, Host, MaxUri, MaxDepth, out _));
        Assert.False(WebContentPolicy.IsPackageUri(uri, Host));
    }

    [Theory]
    [InlineData("/%2e%2e/secret.txt")]
    [InlineData("/%2E%2E/%2E%2E/secret.txt")]
    [InlineData("/../../../secret.txt")]
    public void RelativePath_DotSegmentsNormalizeInsideThePackage(string path)
    {
        // System.Uri (like the browser) removes dot segments, so they can never climb above the origin root.
        Assert.Equal(RequestPathStatus.Ok,
            WebContentPolicy.TryGetRelativePath("https://" + Host + path, Host, MaxUri, MaxDepth, out var relative));
        Assert.Equal("secret.txt", relative);
    }

    [Theory]
    [InlineData("/sub/%2e%2e%2fsecret.txt")]
    [InlineData("/..%5csecret.txt")]
    [InlineData("/a%5cb.txt")]
    [InlineData("/C%3a/Windows/win.ini")]
    [InlineData("/file.txt%3a$DATA")]
    [InlineData("/a%00b.txt")]
    [InlineData("/a%0ab.txt")]
    [InlineData("/")]
    [InlineData("/sub/")]
    [InlineData("/a//b.txt")]
    public void RelativePath_RejectsUnsafePaths(string path)
    {
        Assert.Equal(RequestPathStatus.BadPath,
            WebContentPolicy.TryGetRelativePath("https://" + Host + path, Host, MaxUri, MaxDepth, out var relative));
        Assert.Equal("", relative);
    }

    [Fact]
    public void RelativePath_DoubleEncodingIsDecodedOnlyOnce()
    {
        // %252e%252e decodes once to the literal name "%2e%2e", which is a plain (if odd) file name, never "..".
        Assert.Equal(RequestPathStatus.Ok, WebContentPolicy.TryGetRelativePath(
            "https://" + Host + "/%252e%252e/x.txt", Host, MaxUri, MaxDepth, out var path));
        Assert.Equal("%2e%2e\\x.txt", path);
    }

    [Fact]
    public void RelativePath_EnforcesLengthAndDepth()
    {
        var longUri = "https://" + Host + "/" + new string('a', MaxUri);
        Assert.Equal(RequestPathStatus.TooLong, WebContentPolicy.TryGetRelativePath(longUri, Host, MaxUri, MaxDepth, out _));

        var deep = "https://" + Host + "/" + string.Join('/', Enumerable.Repeat("d", MaxDepth + 1));
        Assert.Equal(RequestPathStatus.BadPath, WebContentPolicy.TryGetRelativePath(deep, Host, MaxUri, MaxDepth, out _));
        var ok = "https://" + Host + "/" + string.Join('/', Enumerable.Repeat("d", MaxDepth));
        Assert.Equal(RequestPathStatus.Ok, WebContentPolicy.TryGetRelativePath(ok, Host, MaxUri, MaxDepth, out _));
    }

    [Theory]
    [InlineData("index.html", "text/html; charset=utf-8")]
    [InlineData("APP.JS", "text/javascript; charset=utf-8")]
    [InlineData("clip.webm", "video/webm")]
    [InlineData("font.woff2", "font/woff2")]
    [InlineData("setup.exe", "application/octet-stream")]
    [InlineData("noext", "application/octet-stream")]
    public void ContentType_UsesAllowlist(string file, string expected) =>
        Assert.Equal(expected, WebContentPolicy.GetContentType(file));
}
