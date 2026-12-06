namespace OpenWallpaperEngine.Core.Library;

/// <summary>Reason a wallpaper package or the library itself was rejected.</summary>
public enum PackageErrorCode
{
    /// <summary>No error; the package loaded successfully.</summary>
    None = 0,

    /// <summary>The package folder has no wallpaper.json file.</summary>
    ManifestNotFound,

    /// <summary>wallpaper.json is not valid JSON or is not a JSON object with the expected field types.</summary>
    InvalidManifest,

    /// <summary>A required manifest field is missing, null, empty or whitespace.</summary>
    MissingRequiredField,

    /// <summary>The entry path is rooted, drive-relative or contains characters that are not allowed.</summary>
    InvalidEntryPath,

    /// <summary>The entry path resolves outside the package folder.</summary>
    PathTraversalDetected,

    /// <summary>The package folder, or something inside it, is a symbolic link or junction.</summary>
    ReparsePointDetected,

    /// <summary>The entry file does not exist.</summary>
    EntryFileNotFound,

    /// <summary>The entry path names a directory instead of a file.</summary>
    EntryIsDirectory,

    /// <summary>Another package that was loaded earlier already uses the same wallpaper id.</summary>
    DuplicateWallpaperId,

    /// <summary>The manifest type is not one this build can render.</summary>
    UnsupportedWallpaperType,

    /// <summary>wallpaper.json is larger than <see cref="WallpaperLibraryService.MaxManifestBytes"/>.</summary>
    ManifestTooLarge,

    /// <summary>The current user is not allowed to read the package or library.</summary>
    AccessDenied,

    /// <summary>The library folder could not be enumerated (for example, the path is a file).</summary>
    LibraryUnavailable,

    /// <summary>An I/O or other unexpected failure occurred while reading the package.</summary>
    UnexpectedError
}
