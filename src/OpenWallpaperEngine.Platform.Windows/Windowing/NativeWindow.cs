using System.Runtime.InteropServices;

namespace OpenWallpaperEngine.Platform.Windows.Windowing;

/// <summary>Read-only checks on window handles owned by someone else. Never creates or destroys windows.</summary>
public static class NativeWindow
{
    /// <summary>True if <paramref name="handle"/> identifies an existing window.</summary>
    public static bool IsAlive(nint handle) => handle != 0 && IsWindow(handle);

    /// <summary>True if the window exists and was created by the calling thread.</summary>
    public static bool IsOwnedByCurrentThread(nint handle) =>
        IsAlive(handle) && GetWindowThreadProcessId(handle, out _) == GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint handle);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
