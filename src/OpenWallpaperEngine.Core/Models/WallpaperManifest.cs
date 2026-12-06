namespace OpenWallpaperEngine.Core.Models;

/// <summary>Metadata for a wallpaper package installed in the local library.</summary>
public sealed class WallpaperManifest
{
    /// <summary>Unique wallpaper id. Duplicates across the library are rejected (case-insensitive).</summary>
    public string Id { get; set; } = "";

    /// <summary>Display title.</summary>
    public string Title { get; set; } = "";

    /// <summary>Renderer identifier. The first supported renderer is "web".</summary>
    public string Type { get; set; } = "web";

    /// <summary>Entry file relative to the package directory.</summary>
    public string Entry { get; set; } = "index.html";

    /// <summary>Optional description shown in the library.</summary>
    public string Description { get; set; } = "";

    /// <summary>Full path of the package folder. Set by the loader; not part of the manifest file.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string FolderPath { get; set; } = "";

    /// <summary>Validated full path of the entry file. Set by the loader; not part of the manifest file.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string EntryPath { get; set; } = "";
}
