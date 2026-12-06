using System.Diagnostics.CodeAnalysis;
using OpenWallpaperEngine.Core.Models;

namespace OpenWallpaperEngine.Core.Library;

/// <summary>
/// Outcome of loading one package folder. Messages are fixed text chosen by the loader: they never
/// repeat manifest contents or absolute paths, so they are safe to show in the UI or write to a log.
/// </summary>
public sealed record PackageLoadResult
{
    /// <summary>Name of the package folder (not its full path).</summary>
    public required string PackageName { get; init; }

    /// <summary>The loaded manifest when <see cref="Success"/> is true; otherwise null.</summary>
    public WallpaperManifest? Manifest { get; init; }

    /// <summary>Why the package was rejected, or <see cref="PackageErrorCode.None"/> on success.</summary>
    public PackageErrorCode ErrorCode { get; init; }

    /// <summary>Human-readable rejection reason, or null on success.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>True when the package was accepted and <see cref="Manifest"/> is set.</summary>
    [MemberNotNullWhen(true, nameof(Manifest))]
    public bool Success => ErrorCode == PackageErrorCode.None && Manifest is not null;

    /// <summary>Creates a successful result.</summary>
    public static PackageLoadResult Loaded(string packageName, WallpaperManifest manifest) =>
        new() { PackageName = packageName, Manifest = manifest };

    /// <summary>Creates a rejected result with the standard message for <paramref name="code"/>.</summary>
    public static PackageLoadResult Rejected(string packageName, PackageErrorCode code, string? message = null) =>
        new() { PackageName = packageName, ErrorCode = code, ErrorMessage = message ?? Describe(code) };

    /// <summary>Returns the standard, content-free message for an error code.</summary>
    public static string Describe(PackageErrorCode code) => code switch
    {
        PackageErrorCode.None => "Loaded.",
        PackageErrorCode.ManifestNotFound => "The folder does not contain wallpaper.json.",
        PackageErrorCode.InvalidManifest => "wallpaper.json is not a valid manifest JSON object.",
        PackageErrorCode.MissingRequiredField => "A required manifest field is missing or empty.",
        PackageErrorCode.InvalidEntryPath => "The entry path is absolute or contains characters that are not allowed.",
        PackageErrorCode.PathTraversalDetected => "The entry path points outside the package folder.",
        PackageErrorCode.ReparsePointDetected => "The package contains a symbolic link or junction, which is not allowed.",
        PackageErrorCode.EntryFileNotFound => "The entry file does not exist.",
        PackageErrorCode.EntryIsDirectory => "The entry path is a folder, not a file.",
        PackageErrorCode.DuplicateWallpaperId => "Another package already uses this wallpaper id.",
        PackageErrorCode.UnsupportedWallpaperType => "The wallpaper type is not supported.",
        PackageErrorCode.ManifestTooLarge =>
            $"wallpaper.json is larger than {WallpaperLibraryService.MaxManifestBytes / 1024} KiB.",
        PackageErrorCode.AccessDenied => "Access to the package was denied.",
        PackageErrorCode.LibraryUnavailable => "The wallpaper library folder could not be read.",
        _ => "The package could not be read."
    };
}
