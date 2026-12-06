using OpenWallpaperEngine.Core.Models;

namespace OpenWallpaperEngine.Core.Library;

/// <summary>Outcome of scanning a wallpaper library folder.</summary>
/// <param name="Results">One result per package folder, accepted or rejected, in scan order.</param>
/// <param name="LibraryError">
/// <see cref="PackageErrorCode.None"/>, or why the library folder itself could not be enumerated.
/// </param>
public sealed record LibraryScanResult(
    IReadOnlyList<PackageLoadResult> Results,
    PackageErrorCode LibraryError = PackageErrorCode.None)
{
    /// <summary>Accepted packages, ordered by title.</summary>
    public IReadOnlyList<WallpaperManifest> Packages { get; } = Results
        .Where(r => r.Success)
        .Select(r => r.Manifest!)
        .OrderBy(m => m.Title, StringComparer.CurrentCultureIgnoreCase)
        .ToArray();

    /// <summary>Rejected packages with their reasons.</summary>
    public IReadOnlyList<PackageLoadResult> Rejected { get; } = Results.Where(r => !r.Success).ToArray();
}
