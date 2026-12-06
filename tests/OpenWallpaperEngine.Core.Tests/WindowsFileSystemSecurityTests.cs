using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using OpenWallpaperEngine.Core.Library;
using Xunit;

namespace OpenWallpaperEngine.Core.Tests;

/// <summary>
/// Tests that need real NTFS features: junctions, symbolic links and ACLs. Junction and ACL tests
/// need no special rights. Symbolic-link tests are skipped (not passed) without the privilege.
/// </summary>
[SupportedOSPlatform("windows")]
[Trait("Category", "WindowsFileSystem")]
public sealed class WindowsFileSystemSecurityTests
{
    private const string ValidManifest =
        """{ "id": "valid", "title": "Valid", "type": "web", "entry": "index.html" }""";

    [WindowsFact]
    public void ResolveEntryPath_RejectsJunctionInEntryChain()
    {
        using var temp = new TemporaryDirectory();
        var outside = Path.Combine(temp.Path, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.html"), "");
        var package = Path.Combine(temp.Path, "package");
        Directory.CreateDirectory(package);
        Links.CreateJunction(Path.Combine(package, "assets"), outside);

        // Textually inside the package, physically outside it.
        Assert.Equal(PackageErrorCode.ReparsePointDetected,
            WallpaperLibraryService.ResolveEntryPath(package, "assets/secret.html", out var resolved));
        Assert.Equal("", resolved);
    }

    [WindowsFact]
    public void ResolveEntryPath_RejectsPackageFolderThatIsJunction()
    {
        using var temp = new TemporaryDirectory();
        var outside = Path.Combine(temp.Path, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "index.html"), "");
        var package = Path.Combine(temp.Path, "package");
        Links.CreateJunction(package, outside);

        Assert.Equal(PackageErrorCode.ReparsePointDetected,
            WallpaperLibraryService.ResolveEntryPath(package, "index.html", out _));
    }

    [WindowsFact]
    public void Scan_RejectsJunctionInEntryChain()
    {
        using var temp = new TemporaryDirectory();
        var library = Path.Combine(temp.Path, "library");
        var outside = Path.Combine(temp.Path, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "index.html"), "");
        var package = Path.Combine(library, "pkg");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "wallpaper.json"),
            """{ "id": "a", "title": "A", "type": "web", "entry": "linked/index.html" }""");
        Links.CreateJunction(Path.Combine(package, "linked"), outside);

        Assert.Equal(PackageErrorCode.ReparsePointDetected,
            Assert.Single(new WallpaperLibraryService().Scan(library).Results).ErrorCode);
    }

    [WindowsFact]
    public void Scan_RejectsJunctionAnywhereInPackageEvenIfEntryIsClean()
    {
        // index.html could load "deep/data/link/..." at runtime, so any link in the tree is rejected.
        using var temp = new TemporaryDirectory();
        var library = Path.Combine(temp.Path, "library");
        var outside = Path.Combine(temp.Path, "outside");
        Directory.CreateDirectory(outside);
        var package = Path.Combine(library, "pkg");
        Directory.CreateDirectory(Path.Combine(package, "deep", "data"));
        File.WriteAllText(Path.Combine(package, "index.html"), "");
        File.WriteAllText(Path.Combine(package, "wallpaper.json"), ValidManifest);
        Links.CreateJunction(Path.Combine(package, "deep", "data", "link"), outside);

        Assert.Equal(PackageErrorCode.ReparsePointDetected,
            Assert.Single(new WallpaperLibraryService().Scan(library).Results).ErrorCode);
    }

    [WindowsFact]
    public void Scan_RejectsHiddenJunction()
    {
        using var temp = new TemporaryDirectory();
        var library = Path.Combine(temp.Path, "library");
        var outside = Path.Combine(temp.Path, "outside");
        Directory.CreateDirectory(outside);
        var package = Path.Combine(library, "pkg");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "index.html"), "");
        File.WriteAllText(Path.Combine(package, "wallpaper.json"), ValidManifest);
        var link = Path.Combine(package, "hidden");
        Links.CreateJunction(link, outside);
        new DirectoryInfo(link).Attributes |= FileAttributes.Hidden | FileAttributes.System;

        Assert.Equal(PackageErrorCode.ReparsePointDetected,
            Assert.Single(new WallpaperLibraryService().Scan(library).Results).ErrorCode);
    }

    [WindowsFact]
    public void Scan_RejectsPackageFolderThatIsJunctionButKeepsOthers()
    {
        using var temp = new TemporaryDirectory();
        var library = Path.Combine(temp.Path, "library");
        var outside = Path.Combine(temp.Path, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "index.html"), "");
        File.WriteAllText(Path.Combine(outside, "wallpaper.json"),
            """{ "id": "linked", "title": "Linked", "type": "web", "entry": "index.html" }""");
        Directory.CreateDirectory(library);
        Links.CreateJunction(Path.Combine(library, "a-linked"), outside);
        var valid = Path.Combine(library, "b-valid");
        Directory.CreateDirectory(valid);
        File.WriteAllText(Path.Combine(valid, "index.html"), "");
        File.WriteAllText(Path.Combine(valid, "wallpaper.json"), ValidManifest);

        var scan = new WallpaperLibraryService().Scan(library);

        Assert.Equal("valid", Assert.Single(scan.Packages).Id);
        var rejected = Assert.Single(scan.Rejected);
        Assert.Equal("a-linked", rejected.PackageName);
        Assert.Equal(PackageErrorCode.ReparsePointDetected, rejected.ErrorCode);
    }

    [SymlinkFact]
    public void Scan_RejectsSymlinkedEntryFile()
    {
        using var temp = new TemporaryDirectory();
        var library = Path.Combine(temp.Path, "library");
        var outside = Path.Combine(temp.Path, "secret.html");
        File.WriteAllText(outside, "");
        var package = Path.Combine(library, "pkg");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "wallpaper.json"), ValidManifest);
        File.CreateSymbolicLink(Path.Combine(package, "index.html"), outside);

        Assert.Equal(PackageErrorCode.ReparsePointDetected,
            WallpaperLibraryService.ResolveEntryPath(package, "index.html", out _));
        Assert.Equal(PackageErrorCode.ReparsePointDetected,
            Assert.Single(new WallpaperLibraryService().Scan(library).Results).ErrorCode);
    }

    [SymlinkFact]
    public void Scan_RejectsSymlinkedManifestBeforeReadingIt()
    {
        using var temp = new TemporaryDirectory();
        var library = Path.Combine(temp.Path, "library");
        var outside = Path.Combine(temp.Path, "outside.json");
        File.WriteAllText(outside, ValidManifest);
        var package = Path.Combine(library, "pkg");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "index.html"), "");
        File.CreateSymbolicLink(Path.Combine(package, "wallpaper.json"), outside);

        Assert.Equal(PackageErrorCode.ReparsePointDetected,
            Assert.Single(new WallpaperLibraryService().Scan(library).Results).ErrorCode);
    }

    [SymlinkFact]
    public void Scan_RejectsDirectorySymlink()
    {
        using var temp = new TemporaryDirectory();
        var library = Path.Combine(temp.Path, "library");
        var outside = Path.Combine(temp.Path, "outside");
        Directory.CreateDirectory(outside);
        var package = Path.Combine(library, "pkg");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "index.html"), "");
        File.WriteAllText(Path.Combine(package, "wallpaper.json"), ValidManifest);
        Directory.CreateSymbolicLink(Path.Combine(package, "assets"), outside);

        Assert.Equal(PackageErrorCode.ReparsePointDetected,
            Assert.Single(new WallpaperLibraryService().Scan(library).Results).ErrorCode);
    }

    [WindowsFact]
    public void Scan_ReportsAccessDeniedManifestAndKeepsOtherPackages()
    {
        using var temp = new TemporaryDirectory();
        temp.CreatePackage("a-denied", ValidManifest.Replace("\"valid\"", "\"denied\""), "index.html");
        temp.CreatePackage("b-valid", ValidManifest, "index.html");
        var manifest = new FileInfo(Path.Combine(temp.Path, "a-denied", "wallpaper.json"));

        var rule = Deny(FileSystemRights.ReadData);
        var security = manifest.GetAccessControl();
        security.AddAccessRule(rule);
        manifest.SetAccessControl(security);
        try
        {
            var scan = new WallpaperLibraryService().Scan(temp.Path);

            Assert.Equal("valid", Assert.Single(scan.Packages).Id);
            var rejected = Assert.Single(scan.Rejected);
            Assert.Equal("a-denied", rejected.PackageName);
            Assert.Equal(PackageErrorCode.AccessDenied, rejected.ErrorCode);
        }
        finally
        {
            security.RemoveAccessRule(rule);
            manifest.SetAccessControl(security);
        }
    }

    [WindowsFact]
    public void Scan_ReportsPackageFolderThatCannotBeListed()
    {
        using var temp = new TemporaryDirectory();
        temp.CreatePackage("a-denied", ValidManifest.Replace("\"valid\"", "\"denied\""), "index.html");
        temp.CreatePackage("b-valid", ValidManifest, "index.html");
        var folder = new DirectoryInfo(Path.Combine(temp.Path, "a-denied"));

        var rule = Deny(FileSystemRights.ListDirectory);
        var security = folder.GetAccessControl();
        security.AddAccessRule(rule);
        folder.SetAccessControl(security);
        try
        {
            var scan = new WallpaperLibraryService().Scan(temp.Path);

            Assert.Equal("valid", Assert.Single(scan.Packages).Id);
            Assert.Equal(PackageErrorCode.AccessDenied, Assert.Single(scan.Rejected).ErrorCode);
        }
        finally
        {
            security.RemoveAccessRule(rule);
            folder.SetAccessControl(security);
        }
    }

    [WindowsFact]
    public void Scan_ReportsLibraryThatCannotBeEnumerated()
    {
        using var temp = new TemporaryDirectory();
        var library = new DirectoryInfo(Path.Combine(temp.Path, "library"));
        library.Create();
        Directory.CreateDirectory(Path.Combine(library.FullName, "pkg"));

        var rule = Deny(FileSystemRights.ListDirectory);
        var security = library.GetAccessControl();
        security.AddAccessRule(rule);
        library.SetAccessControl(security);
        try
        {
            var scan = new WallpaperLibraryService().Scan(library.FullName);

            Assert.Equal(PackageErrorCode.AccessDenied, scan.LibraryError);
            Assert.Empty(scan.Results);
        }
        finally
        {
            security.RemoveAccessRule(rule);
            library.SetAccessControl(security);
        }
    }

    private static FileSystemAccessRule Deny(FileSystemRights rights) =>
        new(WindowsIdentity.GetCurrent().User!, rights, AccessControlType.Deny);
}
