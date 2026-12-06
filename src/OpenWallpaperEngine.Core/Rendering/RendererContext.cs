using OpenWallpaperEngine.Core.Models;

namespace OpenWallpaperEngine.Core.Rendering;

/// <summary>
/// A display a renderer draws on, in platform-neutral form. Platform code maps its own monitor type
/// to this so Core stays free of Win32. One renderer serves one monitor.
/// </summary>
/// <param name="Id">Stable device identifier, such as the Windows device name.</param>
/// <param name="Left">Left edge in virtual-screen physical pixels.</param>
/// <param name="Top">Top edge in virtual-screen physical pixels.</param>
/// <param name="Width">Width in physical pixels.</param>
/// <param name="Height">Height in physical pixels.</param>
/// <param name="DpiScale">Scale factor relative to 96 DPI (1.0 = 100%).</param>
/// <param name="IsPrimary">True for the primary display.</param>
public sealed record MonitorInfo(string Id, int Left, int Top, int Width, int Height, double DpiScale, bool IsPrimary)
{
    /// <summary>The monitor's size as a <see cref="RenderSize"/>.</summary>
    public RenderSize Size => new(Width, Height, DpiScale);
}

/// <summary>Size of a rendering surface.</summary>
/// <param name="Width">Width in physical pixels; must be positive.</param>
/// <param name="Height">Height in physical pixels; must be positive.</param>
/// <param name="DpiScale">Scale factor relative to 96 DPI; must be positive and finite.</param>
public readonly record struct RenderSize(int Width, int Height, double DpiScale = 1.0);

/// <summary>User or policy settings a renderer should honour.</summary>
public sealed record RendererOptions
{
    private readonly int? _maxFrameRate;

    /// <summary>Default options: muted, renderer-chosen frame rate.</summary>
    public static RendererOptions Default { get; } = new();

    /// <summary>Frame-rate cap, or null to let the renderer decide. Must be positive when set.</summary>
    public int? MaxFrameRate
    {
        get => _maxFrameRate;
        init
        {
            if (value is <= 0)
                throw new ArgumentOutOfRangeException(nameof(MaxFrameRate), "Frame-rate cap must be positive.");
            _maxFrameRate = value;
        }
    }

    /// <summary>True to keep wallpaper audio muted. Defaults to true.</summary>
    public bool Muted { get; init; } = true;
}

/// <summary>Everything a renderer needs to show one wallpaper on one monitor.</summary>
/// <remarks>
/// Cancellation is passed to each lifecycle call rather than stored here, so every operation can be
/// cancelled on its own; disposing the renderer cancels whatever is still running.
/// </remarks>
public sealed class RendererContext
{
    /// <summary>Creates a context for a wallpaper that was accepted by the library loader.</summary>
    /// <exception cref="ArgumentException">The manifest has no validated entry path.</exception>
    public RendererContext(WallpaperManifest wallpaper, MonitorInfo monitor, RendererOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(wallpaper);
        ArgumentNullException.ThrowIfNull(monitor);
        if (string.IsNullOrWhiteSpace(wallpaper.EntryPath) || string.IsNullOrWhiteSpace(wallpaper.Type))
        {
            throw new ArgumentException(
                "The wallpaper has no validated entry path or type; load it through WallpaperLibraryService.",
                nameof(wallpaper));
        }

        Wallpaper = wallpaper;
        WallpaperType = wallpaper.Type;
        EntryPath = wallpaper.EntryPath;
        Monitor = monitor;
        Options = options ?? RendererOptions.Default;
    }

    /// <summary>Wallpaper metadata.</summary>
    public WallpaperManifest Wallpaper { get; }

    /// <summary>Renderer type, captured at construction (the manifest object itself is mutable).</summary>
    public string WallpaperType { get; }

    /// <summary>Validated full path of the entry file, captured at construction.</summary>
    public string EntryPath { get; }

    /// <summary>The monitor this renderer draws on.</summary>
    public MonitorInfo Monitor { get; }

    /// <summary>Rendering configuration.</summary>
    public RendererOptions Options { get; }
}
