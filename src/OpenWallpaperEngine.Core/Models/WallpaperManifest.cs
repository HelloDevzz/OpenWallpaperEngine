namespace OpenWallpaperEngine.Core.Models;

/// <summary>Metadata for a wallpaper package installed in the local library.</summary>
public sealed class WallpaperManifest
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>Renderer identifier. The first supported renderer is "web".</summary>
    public string Type { get; set; } = "web";
    /// <summary>Entry file relative to the package directory.</summary>
    public string Entry { get; set; } = "index.html";
    public string Description { get; set; } = "";

    [System.Text.Json.Serialization.JsonIgnore]
    public string FolderPath { get; set; } = "";

    [System.Text.Json.Serialization.JsonIgnore]
    public string EntryPath { get; set; } = "";
}
