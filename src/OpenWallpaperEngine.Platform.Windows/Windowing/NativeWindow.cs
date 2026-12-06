using System.Runtime.InteropServices;

namespace OpenWallpaperEngine.Platform.Windows.Windowing;

/// <summary>Read-only queries on window handles owned by someone else. Never creates or destroys windows.</summary>
public static class NativeWindow
{
    /// <summary>True if <paramref name="handle"/> identifies an existing window.</summary>
    public static bool IsAlive(nint handle) => handle != 0 && IsWindow(handle);

    /// <summary>True if the window exists and was created by the calling thread.</summary>
    public static bool IsOwnedByCurrentThread(nint handle) =>
        IsAlive(handle) && GetWindowThreadProcessId(handle, out _) == GetCurrentThreadId();

    /// <summary>
    /// The window's client-area size in the pixels its child windows use, or false if the window is gone or
    /// the area is empty (for example while minimized).
    /// </summary>
    public static bool TryGetClientSize(nint handle, out int width, out int height)
    {
        width = height = 0;
        if (!IsAlive(handle) || !GetClientRect(handle, out var rect))
            return false;
        width = rect.Right - rect.Left;
        height = rect.Bottom - rect.Top;
        return width > 0 && height > 0;
    }

    /// <summary>The window's DPI relative to 96 (1.0 = 100%), or 0 if the window is gone.</summary>
    /// <remarks>Requires Windows 10 version 1607 or later.</remarks>
    public static double GetDpiScale(nint handle) => IsAlive(handle) ? GetDpiForWindow(handle) / 96.0 : 0;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint handle, out ClientRect rect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
