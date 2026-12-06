namespace OpenWallpaperEngine.Platform.Windows.Display;

/// <summary>Physical monitor bounds in virtual-screen coordinates.</summary>
public sealed record MonitorDescriptor(
    string DeviceName,
    int Left,
    int Top,
    int Right,
    int Bottom,
    bool IsPrimary)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}
