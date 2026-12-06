using OpenWallpaperEngine.Core.Library;
using Xunit;

namespace OpenWallpaperEngine.Core.Tests;

public sealed class WallpaperLibraryServiceTests
{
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
    }

    [Fact]
    public void TryResolveEntryPath_RejectsRootedPaths()
    {
        using var temp = new TemporaryDirectory();
        var rooted = Path.Combine(temp.Path, "index.html");
        File.WriteAllText(rooted, "<html></html>");

        Assert.False(WallpaperLibraryService.TryResolveEntryPath(temp.Path, rooted, out _));
    }

    [Fact]
    public void TryResolveEntryPath_RejectsMissingFiles()
    {
        using var temp = new TemporaryDirectory();

        Assert.False(WallpaperLibraryService.TryResolveEntryPath(temp.Path, "missing.html", out _));
    }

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

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "OpenWallpaperEngine.Tests", Guid.NewGuid().ToString("N"));

        public TemporaryDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
