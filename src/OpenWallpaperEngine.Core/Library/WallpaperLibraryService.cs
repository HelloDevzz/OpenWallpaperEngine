using System.Text.Json;
using OpenWallpaperEngine.Core.Models;

namespace OpenWallpaperEngine.Core.Library;

/// <summary>Discovers and validates local wallpaper packages.</summary>
/// <remarks>
/// Validation is a load-time check, not a sandbox. The package folder stays writable by the user, so a
/// link could be added after the scan (TOCTOU); renderers must not treat a successful load as proof
/// that later file access stays inside the package. Hard links are not detected.
/// </remarks>
public sealed class WallpaperLibraryService
{
    /// <summary>File name of the manifest every package must contain.</summary>
    public const string ManifestFileName = "wallpaper.json";

    /// <summary>Largest accepted wallpaper.json, in bytes.</summary>
    public const int MaxManifestBytes = 64 * 1024;

    private static readonly HashSet<string> SupportedTypes = new(StringComparer.OrdinalIgnoreCase) { "web" };

    // Everything that cannot appear in a file name, except the two separators. Includes ':' (drive
    // letters, NTFS alternate data streams) and the wildcards '*' and '?'.
    private static readonly char[] InvalidEntryChars =
        Path.GetInvalidFileNameChars().Where(c => c is not '/' and not '\\').ToArray();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Loads valid packages from immediate child directories of <paramref name="libraryPath"/>.
    /// Rejected packages are left out; use <see cref="Scan"/> to see why.
    /// </summary>
    public IReadOnlyList<WallpaperManifest> Load(string libraryPath) => Scan(libraryPath).Packages;

    /// <summary>Scans the library on a thread-pool thread so callers on the UI thread are not blocked.</summary>
    public Task<LibraryScanResult> ScanAsync(string libraryPath, CancellationToken cancellationToken = default) =>
        Task.Run(() => Scan(libraryPath, cancellationToken), cancellationToken);

    /// <summary>
    /// Scans immediate child directories of <paramref name="libraryPath"/> (creating it if missing) and
    /// returns one result per package folder. A failure in one package never hides the others.
    /// </summary>
    public LibraryScanResult Scan(string libraryPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryPath);

        DirectoryInfo[] packageDirectories;
        try
        {
            Directory.CreateDirectory(libraryPath);
            packageDirectories = new DirectoryInfo(libraryPath)
                .GetDirectories("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false })
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (UnauthorizedAccessException)
        {
            return new LibraryScanResult([], PackageErrorCode.AccessDenied);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return new LibraryScanResult([], PackageErrorCode.LibraryUnavailable);
        }

        var results = new List<PackageLoadResult>(packageDirectories.Length);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in packageDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = LoadPackage(directory, cancellationToken);
            if (result.Success && !seenIds.Add(result.Manifest.Id))
                result = PackageLoadResult.Rejected(directory.Name, PackageErrorCode.DuplicateWallpaperId);
            results.Add(result);
        }

        return new LibraryScanResult(results);
    }

    /// <summary>Resolves an entry file while rejecting rooted paths, directory traversal and links.</summary>
    public static bool TryResolveEntryPath(string packageDirectory, string entry, out string entryPath) =>
        ResolveEntryPath(packageDirectory, entry, out entryPath) == PackageErrorCode.None;

    /// <summary>
    /// Resolves <paramref name="entry"/> against <paramref name="packageDirectory"/>. Containment is
    /// checked on the normalized relative path, and every existing segment from the package folder to
    /// the entry file is checked for symbolic links and junctions.
    /// </summary>
    /// <returns><see cref="PackageErrorCode.None"/> and the full entry path, or the rejection reason.</returns>
    public static PackageErrorCode ResolveEntryPath(string packageDirectory, string entry, out string entryPath)
    {
        entryPath = "";
        if (string.IsNullOrWhiteSpace(packageDirectory) || string.IsNullOrWhiteSpace(entry) ||
            Path.IsPathRooted(entry) || entry.IndexOfAny(InvalidEntryChars) >= 0)
        {
            return PackageErrorCode.InvalidEntryPath;
        }

        try
        {
            var root = Path.GetFullPath(packageDirectory);
            var candidate = Path.GetFullPath(entry, root);
            var relative = Path.GetRelativePath(root, candidate);

            if (relative == ".")
                return PackageErrorCode.EntryIsDirectory;
            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                Path.IsPathRooted(relative))
            {
                return PackageErrorCode.PathTraversalDetected;
            }

            if (IsLink(new DirectoryInfo(root)))
                return PackageErrorCode.ReparsePointDetected;

            FileSystemInfo current = new DirectoryInfo(root);
            foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
            {
                var path = Path.Combine(current.FullName, segment);
                current = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
                if (IsLink(current))
                    return PackageErrorCode.ReparsePointDetected;
                if (!current.Exists)
                    return PackageErrorCode.EntryFileNotFound;
            }

            if (current is DirectoryInfo)
                return PackageErrorCode.EntryIsDirectory;

            entryPath = candidate;
            return PackageErrorCode.None;
        }
        catch (UnauthorizedAccessException)
        {
            return PackageErrorCode.AccessDenied;
        }
        catch (PathTooLongException)
        {
            return PackageErrorCode.InvalidEntryPath;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return PackageErrorCode.InvalidEntryPath;
        }
        catch (IOException)
        {
            return PackageErrorCode.UnexpectedError;
        }
    }

    private static PackageLoadResult LoadPackage(DirectoryInfo directory, CancellationToken cancellationToken)
    {
        var name = directory.Name;
        try
        {
            // Links are rejected before anything is read, so the manifest itself is never read through one.
            if (IsLink(directory) || ContainsLink(directory, cancellationToken))
                return PackageLoadResult.Rejected(name, PackageErrorCode.ReparsePointDetected);

            var manifestFile = new FileInfo(Path.Combine(directory.FullName, ManifestFileName));
            if (!manifestFile.Exists)
                return PackageLoadResult.Rejected(name, PackageErrorCode.ManifestNotFound);

            var json = ReadBounded(manifestFile.FullName);
            if (json is null)
                return PackageLoadResult.Rejected(name, PackageErrorCode.ManifestTooLarge);

            ManifestDocument? document;
            try
            {
                document = JsonSerializer.Deserialize<ManifestDocument>(json, JsonOptions);
            }
            catch (JsonException)
            {
                return PackageLoadResult.Rejected(name, PackageErrorCode.InvalidManifest);
            }

            if (document is null)
                return PackageLoadResult.Rejected(name, PackageErrorCode.InvalidManifest);

            var missing = string.IsNullOrWhiteSpace(document.Id) ? "id"
                : string.IsNullOrWhiteSpace(document.Title) ? "title"
                : string.IsNullOrWhiteSpace(document.Type) ? "type"
                : string.IsNullOrWhiteSpace(document.Entry) ? "entry"
                : null;
            if (missing is not null)
            {
                return PackageLoadResult.Rejected(name, PackageErrorCode.MissingRequiredField,
                    $"Required field '{missing}' is missing or empty.");
            }

            if (!SupportedTypes.Contains(document.Type!))
                return PackageLoadResult.Rejected(name, PackageErrorCode.UnsupportedWallpaperType);

            var entryResult = ResolveEntryPath(directory.FullName, document.Entry!, out var entryPath);
            if (entryResult != PackageErrorCode.None)
                return PackageLoadResult.Rejected(name, entryResult);

            return PackageLoadResult.Loaded(name, new WallpaperManifest
            {
                Id = document.Id!,
                Title = document.Title!,
                Type = document.Type!,
                Entry = document.Entry!,
                Description = document.Description ?? "",
                FolderPath = Path.GetFullPath(directory.FullName),
                EntryPath = entryPath
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            return PackageLoadResult.Rejected(name, PackageErrorCode.AccessDenied);
        }
        catch (Exception)
        {
            // Per-package isolation: one unreadable package must not abort the whole scan.
            return PackageLoadResult.Rejected(name, PackageErrorCode.UnexpectedError);
        }
    }

    /// <summary>Reads at most <see cref="MaxManifestBytes"/>; returns null if the file is larger.</summary>
    private static byte[]? ReadBounded(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > MaxManifestBytes)
            return null;

        // Read one byte past the limit in case the file grew after the length check.
        var buffer = new byte[MaxManifestBytes + 1];
        int total = 0, read;
        while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
            total += read;
        if (total > MaxManifestBytes)
            return null;

        var start = total >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF ? 3 : 0; // UTF-8 BOM
        return buffer[start..total];
    }

    /// <summary>Walks the package tree without following links; true if any entry is a link.</summary>
    private static bool ContainsLink(DirectoryInfo root, CancellationToken cancellationToken)
    {
        // AttributesToSkip = 0: hidden/system entries must be checked too.
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var item in directory.EnumerateFileSystemInfos("*", options))
            {
                if (IsLink(item))
                    return true;
                if (item is DirectoryInfo child)
                    pending.Push(child);
            }
        }

        return false;
    }

    // Only symbolic links and junctions report a LinkTarget. Other reparse points, such as OneDrive
    // cloud placeholders, stay in place and are allowed. Attributes is -1 (all bits) for missing paths.
    private static bool IsLink(FileSystemInfo item) =>
        item.Attributes != (FileAttributes)(-1) &&
        (item.Attributes & FileAttributes.ReparsePoint) != 0 &&
        item.LinkTarget is not null;

    /// <summary>Raw manifest shape; nullable so missing and null fields can be reported.</summary>
    private sealed class ManifestDocument
    {
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string? Type { get; set; }
        public string? Entry { get; set; }
        public string? Description { get; set; }
    }
}
