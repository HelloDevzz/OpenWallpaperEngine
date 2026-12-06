using System.Text.Json;
using OpenWallpaperEngine.Core.Models;

namespace OpenWallpaperEngine.Core.Library;

/// <summary>Discovers and validates local wallpaper packages.</summary>
public sealed class WallpaperLibraryService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Loads packages from immediate child directories of <paramref name="libraryPath"/>.
    /// Each package must contain a wallpaper.json manifest.
    /// </summary>
    public IReadOnlyList<WallpaperManifest> Load(string libraryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryPath);
        Directory.CreateDirectory(libraryPath);

        var result = new List<WallpaperManifest>();
        foreach (var packageDirectory in Directory.EnumerateDirectories(libraryPath, "*", SearchOption.TopDirectoryOnly))
        {
            var manifestPath = Path.Combine(packageDirectory, "wallpaper.json");
            if (!File.Exists(manifestPath))
                continue;

            try
            {
                var json = File.ReadAllText(manifestPath);
                var manifest = JsonSerializer.Deserialize<WallpaperManifest>(json, JsonOptions);
                if (manifest is null ||
                    string.IsNullOrWhiteSpace(manifest.Id) ||
                    string.IsNullOrWhiteSpace(manifest.Title) ||
                    string.IsNullOrWhiteSpace(manifest.Type) ||
                    string.IsNullOrWhiteSpace(manifest.Entry))
                {
                    continue;
                }

                if (!TryResolveEntryPath(packageDirectory, manifest.Entry, out var entryPath))
                    continue;

                manifest.FolderPath = Path.GetFullPath(packageDirectory);
                manifest.EntryPath = entryPath;
                result.Add(manifest);
            }
            catch (JsonException)
            {
                // Ignore malformed third-party packages. The UI can add diagnostics later.
            }
            catch (IOException)
            {
                // Ignore packages that cannot currently be read.
            }
            catch (UnauthorizedAccessException)
            {
                // Ignore packages the current user cannot access.
            }
        }

        return result.OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    /// <summary>Resolves an entry file while rejecting rooted paths and directory traversal.</summary>
    public static bool TryResolveEntryPath(string packageDirectory, string entry, out string entryPath)
    {
        entryPath = "";
        if (string.IsNullOrWhiteSpace(packageDirectory) || string.IsNullOrWhiteSpace(entry) || Path.IsPathRooted(entry))
            return false;

        try
        {
            var root = Path.GetFullPath(packageDirectory);
            var candidate = Path.GetFullPath(Path.Combine(root, entry));
            var rootWithSeparator = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            if (!candidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate))
                return false;

            entryPath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
}
