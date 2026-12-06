using System.Diagnostics;
using Xunit;

namespace OpenWallpaperEngine.Core.Tests;

/// <summary>Unique temp folder, deleted on dispose. Links inside it are removed, not followed.</summary>
internal sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "OpenWallpaperEngine.Tests", Guid.NewGuid().ToString("N"));

    public TemporaryDirectory() => Directory.CreateDirectory(Path);

    public string CreatePackage(string name, string manifestJson, params string[] files)
    {
        var folder = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(System.IO.Path.Combine(folder, "wallpaper.json"), manifestJson);
        foreach (var file in files)
        {
            var full = System.IO.Path.Combine(folder, file);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "<html></html>");
        }

        return folder;
    }

    public void Dispose()
    {
        if (!Directory.Exists(Path))
            return;

        // Recursive delete fails with access denied on junctions, so unlink them first (never following them).
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
        foreach (var link in new DirectoryInfo(Path).EnumerateFileSystemInfos("*", options)
                     .Where(i => i.LinkTarget is not null).ToArray())
        {
            link.Attributes = FileAttributes.Normal | (link.Attributes & FileAttributes.Directory);
            link.Delete();
        }

        Directory.Delete(Path, recursive: true);
    }
}

/// <summary>Runs only on Windows.</summary>
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Requires Windows.";
    }
}

/// <summary>Runs only on Windows.</summary>
internal sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Requires Windows.";
    }
}

/// <summary>
/// Runs only when this process can create symbolic links (Windows needs Developer Mode or admin).
/// Otherwise the test is reported as skipped, never as passed.
/// </summary>
internal sealed class SymlinkFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> CanCreate = new(Probe);

    public SymlinkFactAttribute()
    {
        if (!CanCreate.Value)
            Skip = "Requires the symbolic-link privilege (Developer Mode or elevation).";
    }

    private static bool Probe()
    {
        using var temp = new TemporaryDirectory();
        try
        {
            var target = Path.Combine(temp.Path, "target.txt");
            File.WriteAllText(target, "");
            File.CreateSymbolicLink(Path.Combine(temp.Path, "link.txt"), target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

internal static class Links
{
    /// <summary>Creates an NTFS junction with mklink /J, which needs no special privilege.</summary>
    public static void CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"mklink /J failed: {process.StandardError.ReadToEnd()}");
    }
}
