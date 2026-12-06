using OpenWallpaperEngine.Core.Library;
using Xunit;

namespace OpenWallpaperEngine.Core.Tests;

public sealed class WallpaperLibraryServiceTests
{
    private const string ValidManifest =
        """{ "id": "valid", "title": "Valid wallpaper", "type": "web", "entry": "index.html" }""";

    // ---- TryResolveEntryPath / ResolveEntryPath ----

    [Fact]
    public void TryResolveEntryPath_AcceptsExistingRelativeFile()
    {
        using var temp = new TemporaryDirectory();
        var entry = Path.Combine(temp.Path, "index.html");
        File.WriteAllText(entry, "<html></html>");

        var result = WallpaperLibraryService.TryResolveEntryPath(temp.Path, "index.html", out var resolved);

        Assert.True(result);
        Assert.Equal(Path.GetFullPath(entry), resolved);
    }

    [Theory]
    [InlineData("sub/page.html")]
    [InlineData("sub\\page.html")]
    [InlineData("sub/../sub/page.html")]
    [InlineData("./sub/page.html")]
    public void ResolveEntryPath_AcceptsNestedFileInsidePackage(string entry)
    {
        using var temp = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "sub"));
        File.WriteAllText(Path.Combine(temp.Path, "sub", "page.html"), "");

        var code = WallpaperLibraryService.ResolveEntryPath(temp.Path, entry, out var resolved);

        Assert.Equal(PackageErrorCode.None, code);
        Assert.Equal(Path.Combine(temp.Path, "sub", "page.html"), resolved);
    }

    [Fact]
    public void TryResolveEntryPath_RejectsDirectoryTraversal()
    {
        using var temp = new TemporaryDirectory();
        var package = Path.Combine(temp.Path, "package");
        Directory.CreateDirectory(package);
        var outside = Path.Combine(temp.Path, "outside.html");
        File.WriteAllText(outside, "outside");

        var result = WallpaperLibraryService.TryResolveEntryPath(package, Path.Combine("..", "outside.html"), out _);

        Assert.False(result);
        Assert.Equal(PackageErrorCode.PathTraversalDetected,
            WallpaperLibraryService.ResolveEntryPath(package, "../outside.html", out _));
    }

    [Theory]
    [InlineData("sub/../../outside.html")]
    [InlineData("sub/./../../outside.html")]
    [InlineData("sub\\..\\..\\outside.html")]
    [InlineData("../package/../outside.html")]
    [InlineData("..")]
    [InlineData("../..")]
    public void ResolveEntryPath_RejectsNestedTraversal(string entry)
    {
        using var temp = new TemporaryDirectory();
        var package = Path.Combine(temp.Path, "package");
        Directory.CreateDirectory(Path.Combine(package, "sub"));
        File.WriteAllText(Path.Combine(temp.Path, "outside.html"), "outside");

        Assert.Equal(PackageErrorCode.PathTraversalDetected,
            WallpaperLibraryService.ResolveEntryPath(package, entry, out var resolved));
        Assert.Equal("", resolved);
    }

    [Fact]
    public void ResolveEntryPath_RejectsSiblingFolderSharingPrefix()
    {
        // "package-evil" starts with "package"; a plain StartsWith(root) check without a separator would accept it.
        using var temp = new TemporaryDirectory();
        var package = Path.Combine(temp.Path, "package");
        var sibling = Path.Combine(temp.Path, "package-evil");
        Directory.CreateDirectory(package);
        Directory.CreateDirectory(sibling);
        File.WriteAllText(Path.Combine(sibling, "index.html"), "");

        Assert.Equal(PackageErrorCode.PathTraversalDetected,
            WallpaperLibraryService.ResolveEntryPath(package, "../package-evil/index.html", out _));
    }

    [Fact]
    public void TryResolveEntryPath_RejectsRootedPaths()
    {
        using var temp = new TemporaryDirectory();
        var rooted = Path.Combine(temp.Path, "index.html");
        File.WriteAllText(rooted, "<html></html>");

        Assert.False(WallpaperLibraryService.TryResolveEntryPath(temp.Path, rooted, out _));
        Assert.Equal(PackageErrorCode.InvalidEntryPath,
            WallpaperLibraryService.ResolveEntryPath(temp.Path, rooted, out _));
    }

    [WindowsTheory]
    [InlineData("C:index.html")]           // drive-relative
    [InlineData("\\index.html")]           // root of current drive
    [InlineData("/index.html")]
    [InlineData("\\\\server\\share\\index.html")]
    [InlineData("\\\\?\\C:\\index.html")]
    [InlineData("\\\\.\\C:\\index.html")]
    public void ResolveEntryPath_RejectsWindowsRootedForms(string entry)
    {
        using var temp = new TemporaryDirectory();

        Assert.Equal(PackageErrorCode.InvalidEntryPath,
            WallpaperLibraryService.ResolveEntryPath(temp.Path, entry, out _));
    }

    [WindowsTheory]
    [InlineData("index.html:stream")]      // NTFS alternate data stream
    [InlineData("in*dex.html")]
    [InlineData("index?.html")]
    [InlineData("index\0.html")]
    [InlineData("index|.html")]
    [InlineData("index<.html")]
    public void ResolveEntryPath_RejectsInvalidCharacters(string entry)
    {
        using var temp = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "index.html"), "");

        Assert.Equal(PackageErrorCode.InvalidEntryPath,
            WallpaperLibraryService.ResolveEntryPath(temp.Path, entry, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveEntryPath_RejectsEmptyEntry(string entry)
    {
        using var temp = new TemporaryDirectory();

        Assert.Equal(PackageErrorCode.InvalidEntryPath,
            WallpaperLibraryService.ResolveEntryPath(temp.Path, entry, out _));
    }

    [Fact]
    public void TryResolveEntryPath_RejectsMissingFiles()
    {
        using var temp = new TemporaryDirectory();

        Assert.False(WallpaperLibraryService.TryResolveEntryPath(temp.Path, "missing.html", out _));
        Assert.Equal(PackageErrorCode.EntryFileNotFound,
            WallpaperLibraryService.ResolveEntryPath(temp.Path, "missing/page.html", out _));
    }

    [Fact]
    public void ResolveEntryPath_RejectsFileUsedAsFolder()
    {
        using var temp = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "index.html"), "");

        Assert.Equal(PackageErrorCode.EntryFileNotFound,
            WallpaperLibraryService.ResolveEntryPath(temp.Path, "index.html/page.html", out _));
    }

    [Theory]
    [InlineData("sub")]
    [InlineData("sub/")]
    [InlineData(".")]
    [InlineData("sub/..")]
    public void ResolveEntryPath_RejectsDirectoryEntry(string entry)
    {
        using var temp = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "sub"));

        Assert.Equal(PackageErrorCode.EntryIsDirectory,
            WallpaperLibraryService.ResolveEntryPath(temp.Path, entry, out _));
    }

    // ---- Load / Scan ----

    [Fact]
    public void Load_ReturnsOnlyValidPackages()
    {
        using var temp = new TemporaryDirectory();
        var valid = Path.Combine(temp.Path, "valid");
        Directory.CreateDirectory(valid);
        File.WriteAllText(Path.Combine(valid, "index.html"), "<html></html>");
        File.WriteAllText(Path.Combine(valid, "wallpaper.json"), """
            { "id": "valid", "title": "Valid wallpaper", "type": "web", "entry": "index.html" }
            """);

        var invalid = Path.Combine(temp.Path, "invalid");
        Directory.CreateDirectory(invalid);
        File.WriteAllText(Path.Combine(invalid, "wallpaper.json"), """
            { "id": "invalid", "title": "Traversal", "type": "web", "entry": "../outside.html" }
            """);

        var result = new WallpaperLibraryService().Load(temp.Path);

        var wallpaper = Assert.Single(result);
        Assert.Equal("valid", wallpaper.Id);
        Assert.Equal(Path.Combine(valid, "index.html"), wallpaper.EntryPath);
    }

    [Fact]
    public void Scan_LoadsValidPackageWithAllFields()
    {
        using var temp = new TemporaryDirectory();
        var folder = temp.CreatePackage("pkg", """
            { "ID": "my-id", "Title": "Mine", "TYPE": "Web", "entry": "index.html", "description": "desc", "extra": 1 }
            """, "index.html");

        var scan = new WallpaperLibraryService().Scan(temp.Path);

        var result = Assert.Single(scan.Results);
        Assert.True(result.Success);
        Assert.Equal(PackageErrorCode.None, result.ErrorCode);
        Assert.Null(result.ErrorMessage);
        Assert.Equal("pkg", result.PackageName);
        Assert.Equal("my-id", result.Manifest.Id);
        Assert.Equal("Mine", result.Manifest.Title);
        Assert.Equal("desc", result.Manifest.Description);
        Assert.Equal(folder, result.Manifest.FolderPath);
        Assert.Empty(scan.Rejected);
        Assert.Equal(PackageErrorCode.None, scan.LibraryError);
    }

    [Fact]
    public void Scan_AcceptsManifestWithUtf8Bom()
    {
        using var temp = new TemporaryDirectory();
        var folder = temp.CreatePackage("pkg", "", "index.html");
        File.WriteAllText(Path.Combine(folder, "wallpaper.json"), ValidManifest, new System.Text.UTF8Encoding(true));

        Assert.True(Assert.Single(new WallpaperLibraryService().Scan(temp.Path).Results).Success);
    }

    [Fact]
    public void Scan_DefaultsNullDescriptionToEmpty()
    {
        using var temp = new TemporaryDirectory();
        temp.CreatePackage("pkg", """{ "id": "a", "title": "A", "type": "web", "entry": "index.html", "description": null }""", "index.html");

        Assert.Equal("", Assert.Single(new WallpaperLibraryService().Load(temp.Path)).Description);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("42")]
    [InlineData("""{ "id": 5, "title": "A", "type": "web", "entry": "index.html" }""")]
    [InlineData("""{ "id": "a", "title": ["A"], "type": "web", "entry": "index.html" }""")]
    [InlineData("""{ "id": "a", "title": "A", "type": "web", "entry": "index.html" } trailing""")]
    public void Scan_RejectsInvalidJson(string json)
    {
        AssertRejected(json, PackageErrorCode.InvalidManifest);
    }

    [Theory]
    [InlineData("""{ "title": "A", "type": "web", "entry": "index.html" }""", "id")]
    [InlineData("""{ "id": "a", "type": "web", "entry": "index.html" }""", "title")]
    [InlineData("""{ "id": "a", "title": "A", "entry": "index.html" }""", "type")]
    [InlineData("""{ "id": "a", "title": "A", "type": "web" }""", "entry")]
    [InlineData("{}", "id")]
    public void Scan_RejectsMissingRequiredFields(string json, string field)
    {
        var result = AssertRejected(json, PackageErrorCode.MissingRequiredField);
        Assert.Contains($"'{field}'", result.ErrorMessage);
    }

    [Theory]
    [InlineData("""{ "id": null, "title": "A", "type": "web", "entry": "index.html" }""")]
    [InlineData("""{ "id": "a", "title": null, "type": "web", "entry": "index.html" }""")]
    [InlineData("""{ "id": "a", "title": "A", "type": null, "entry": "index.html" }""")]
    [InlineData("""{ "id": "a", "title": "A", "type": "web", "entry": null }""")]
    [InlineData("""{ "id": "", "title": "A", "type": "web", "entry": "index.html" }""")]
    [InlineData("""{ "id": "a", "title": "   ", "type": "web", "entry": "index.html" }""")]
    [InlineData("""{ "id": "a", "title": "A", "type": "web", "entry": "\t" }""")]
    public void Scan_RejectsNullOrEmptyRequiredFields(string json)
    {
        AssertRejected(json, PackageErrorCode.MissingRequiredField);
    }

    [Theory]
    [InlineData("video")]
    [InlineData("scene")]
    [InlineData("exe")]
    [InlineData("web ")]
    public void Scan_RejectsUnsupportedType(string type)
    {
        AssertRejected($$"""{ "id": "a", "title": "A", "type": "{{type}}", "entry": "index.html" }""",
            PackageErrorCode.UnsupportedWallpaperType);
    }

    [Theory]
    [InlineData("../outside.html", PackageErrorCode.PathTraversalDetected)]
    [InlineData("sub/../../outside.html", PackageErrorCode.PathTraversalDetected)]
    [InlineData("missing.html", PackageErrorCode.EntryFileNotFound)]
    [InlineData("sub", PackageErrorCode.EntryIsDirectory)]
    public void Scan_ReportsEntryPathProblems(string entry, PackageErrorCode expected)
    {
        using var temp = new TemporaryDirectory();
        var folder = temp.CreatePackage("pkg", $$"""{ "id": "a", "title": "A", "type": "web", "entry": "{{entry}}" }""",
            "sub/page.html");
        File.WriteAllText(Path.Combine(temp.Path, "outside.html"), "");

        var result = Assert.Single(new WallpaperLibraryService().Scan(temp.Path).Results);

        Assert.Equal(expected, result.ErrorCode);
        Assert.True(Directory.Exists(folder));
    }

    [WindowsFact]
    public void Scan_RejectsAbsoluteEntry()
    {
        using var temp = new TemporaryDirectory();
        var outside = Path.Combine(temp.Path, "outside.html");
        File.WriteAllText(outside, "");
        var json = $$"""{ "id": "a", "title": "A", "type": "web", "entry": "{{outside.Replace("\\", "\\\\")}}" }""";
        temp.CreatePackage("pkg", json);

        Assert.Equal(PackageErrorCode.InvalidEntryPath,
            Assert.Single(new WallpaperLibraryService().Scan(temp.Path).Results).ErrorCode);
    }

    [Fact]
    public void Scan_RejectsDuplicateIdsKeepingFirstFolderByName()
    {
        using var temp = new TemporaryDirectory();
        temp.CreatePackage("b-second", """{ "id": "SAME", "title": "B", "type": "web", "entry": "index.html" }""", "index.html");
        temp.CreatePackage("a-first", """{ "id": "same", "title": "A", "type": "web", "entry": "index.html" }""", "index.html");

        var scan = new WallpaperLibraryService().Scan(temp.Path);

        Assert.Equal("A", Assert.Single(scan.Packages).Title); // "A" lives in folder a-first
        var rejected = Assert.Single(scan.Rejected);
        Assert.Equal("b-second", rejected.PackageName);
        Assert.Equal(PackageErrorCode.DuplicateWallpaperId, rejected.ErrorCode);
    }

    [Fact]
    public void Scan_RejectsOversizedManifestWithoutParsingIt()
    {
        using var temp = new TemporaryDirectory();
        var padding = new string('x', WallpaperLibraryService.MaxManifestBytes);
        temp.CreatePackage("pkg", $$"""{ "id": "a", "title": "A", "type": "web", "entry": "index.html", "description": "{{padding}}" }""", "index.html");

        Assert.Equal(PackageErrorCode.ManifestTooLarge,
            Assert.Single(new WallpaperLibraryService().Scan(temp.Path).Results).ErrorCode);
    }

    [Fact]
    public void Scan_AcceptsManifestExactlyAtSizeLimit()
    {
        using var temp = new TemporaryDirectory();
        const string prefix = "{ \"id\": \"a\", \"title\": \"A\", \"type\": \"web\", \"entry\": \"index.html\", \"description\": \"";
        var padding = new string('x', WallpaperLibraryService.MaxManifestBytes - prefix.Length - 2);
        temp.CreatePackage("pkg", prefix + padding + "\"}", "index.html");

        Assert.Equal(WallpaperLibraryService.MaxManifestBytes,
            new FileInfo(Path.Combine(temp.Path, "pkg", "wallpaper.json")).Length);
        Assert.True(Assert.Single(new WallpaperLibraryService().Scan(temp.Path).Results).Success);
    }

    [Fact]
    public void Scan_ReportsFolderWithoutManifest()
    {
        using var temp = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "not-a-package"));

        var result = Assert.Single(new WallpaperLibraryService().Scan(temp.Path).Results);

        Assert.Equal(PackageErrorCode.ManifestNotFound, result.ErrorCode);
        Assert.Equal("not-a-package", result.PackageName);
    }

    [Fact]
    public void Scan_IgnoresLooseFilesInLibraryRoot()
    {
        using var temp = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "wallpaper.json"), ValidManifest);

        Assert.Empty(new WallpaperLibraryService().Scan(temp.Path).Results);
    }

    [Fact]
    public void Scan_OneBadPackageDoesNotHideOthers()
    {
        using var temp = new TemporaryDirectory();
        temp.CreatePackage("a-broken", "{ broken");
        temp.CreatePackage("b-valid", ValidManifest, "index.html");
        temp.CreatePackage("c-traversal", """{ "id": "c", "title": "C", "type": "web", "entry": "../x.html" }""");

        var scan = new WallpaperLibraryService().Scan(temp.Path);

        Assert.Equal(3, scan.Results.Count);
        Assert.Equal("valid", Assert.Single(scan.Packages).Id);
        Assert.Equal(2, scan.Rejected.Count);
    }

    [Fact]
    public void Scan_ErrorMessagesDoNotExposePathsOrManifestContent()
    {
        using var temp = new TemporaryDirectory();
        const string secret = "SECRET-MANIFEST-VALUE";
        temp.CreatePackage("p1", $$"""{ "id": "a", "title": "A", "type": "{{secret}}", "entry": "index.html" }""");
        temp.CreatePackage("p2", $$"""{ "id": "b", "title": "B", "type": "web", "entry": "../{{secret}}.html" }""");
        temp.CreatePackage("p3", $$"""{ "id": "c", "title": "C", "type": "web", "entry": "{{secret}}.html" }""");
        temp.CreatePackage("p4", $$"""{ "{{secret}}": """);

        var scan = new WallpaperLibraryService().Scan(temp.Path);

        Assert.Equal(4, scan.Rejected.Count);
        foreach (var result in scan.Rejected)
        {
            Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
            Assert.DoesNotContain(secret, result.ErrorMessage);
            Assert.DoesNotContain(temp.Path, result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Path.GetTempPath(), result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Scan_CreatesMissingLibraryFolder()
    {
        using var temp = new TemporaryDirectory();
        var library = Path.Combine(temp.Path, "new-library");

        var scan = new WallpaperLibraryService().Scan(library);

        Assert.True(Directory.Exists(library));
        Assert.Empty(scan.Results);
        Assert.Equal(PackageErrorCode.None, scan.LibraryError);
    }

    [Fact]
    public void Scan_ReportsLibraryPathThatIsAFile()
    {
        using var temp = new TemporaryDirectory();
        var file = Path.Combine(temp.Path, "library.txt");
        File.WriteAllText(file, "");

        var scan = new WallpaperLibraryService().Scan(file);

        Assert.Equal(PackageErrorCode.LibraryUnavailable, scan.LibraryError);
        Assert.Empty(scan.Results);
    }

    [Fact]
    public async Task ScanAsync_HonoursCancellation()
    {
        using var temp = new TemporaryDirectory();
        temp.CreatePackage("pkg", ValidManifest, "index.html");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new WallpaperLibraryService().ScanAsync(temp.Path, cts.Token));
    }

    [Fact]
    public async Task ScanAsync_ReturnsSameResultAsScan()
    {
        using var temp = new TemporaryDirectory();
        temp.CreatePackage("pkg", ValidManifest, "index.html");

        var scan = await new WallpaperLibraryService().ScanAsync(temp.Path);

        Assert.Equal("valid", Assert.Single(scan.Packages).Id);
    }

    private static PackageLoadResult AssertRejected(string manifestJson, PackageErrorCode expected)
    {
        using var temp = new TemporaryDirectory();
        temp.CreatePackage("pkg", manifestJson, "index.html");

        var result = Assert.Single(new WallpaperLibraryService().Scan(temp.Path).Results);

        Assert.False(result.Success);
        Assert.Null(result.Manifest);
        Assert.Equal(expected, result.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
        return result;
    }
}
