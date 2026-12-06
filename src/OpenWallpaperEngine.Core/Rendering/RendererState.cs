namespace OpenWallpaperEngine.Core.Rendering;

/// <summary>Lifecycle state of an <see cref="IWallpaperRenderer"/>.</summary>
public enum RendererState
{
    /// <summary>Constructed; no resources allocated yet.</summary>
    Created,

    /// <summary><see cref="IWallpaperRenderer.InitializeAsync"/> is running.</summary>
    Initializing,

    /// <summary>Initialized and ready to load the wallpaper.</summary>
    Ready,

    /// <summary><see cref="IWallpaperRenderer.LoadAsync"/> is running.</summary>
    Loading,

    /// <summary>The wallpaper is loaded and playing.</summary>
    Running,

    /// <summary>Playback is paused; resources stay allocated.</summary>
    Paused,

    /// <summary>
    /// An operation threw or was cancelled while running. Only disposal is allowed; the host should
    /// dispose this renderer and create a new one to retry.
    /// </summary>
    Failed,

    /// <summary>Disposed; every lifecycle call throws <see cref="ObjectDisposedException"/>.</summary>
    Disposed
}

/// <summary>Diagnostics data for <see cref="IWallpaperRenderer.StateChanged"/>.</summary>
/// <param name="previous">State before the change.</param>
/// <param name="current">State after the change.</param>
/// <param name="error">The exception that caused the change, if any.</param>
public sealed class RendererStateChangedEventArgs(RendererState previous, RendererState current, Exception? error)
    : EventArgs
{
    /// <summary>State before the change.</summary>
    public RendererState Previous { get; } = previous;

    /// <summary>State after the change.</summary>
    public RendererState Current { get; } = current;

    /// <summary>
    /// The exception behind a move to <see cref="RendererState.Failed"/>, or a disposal error; otherwise null.
    /// May contain paths or other details: do not show it to users unfiltered.
    /// </summary>
    public Exception? Error { get; } = error;
}
