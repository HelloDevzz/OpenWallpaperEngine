namespace OpenWallpaperEngine.Core.Rendering;

/// <summary>
/// Renders one wallpaper on one monitor. The host owns the lifetime: it creates renderers through an
/// <see cref="IRendererFactory"/>, drives the lifecycle and disposes them.
/// </summary>
/// <remarks>
/// <para>Transitions: Created → Initializing → Ready → Loading → Running ⇄ Paused. Resize is allowed in
/// Ready, Running and Paused. Any state can be disposed. A failure or cancellation while an operation
/// runs moves the renderer to <see cref="RendererState.Failed"/>.</para>
/// <para>Calls are serialized: a call made while another is running waits for it. Calls not allowed in the
/// current state throw <see cref="InvalidOperationException"/>; calls after disposal throw
/// <see cref="ObjectDisposedException"/>.</para>
/// <para>A renderer must not create desktop-level windows on its own or bypass the host's monitor policy.</para>
/// </remarks>
public interface IWallpaperRenderer : IAsyncDisposable
{
    /// <summary>The wallpaper, monitor and options this renderer was created for.</summary>
    RendererContext Context { get; }

    /// <summary>Current lifecycle state. Safe to read from any thread.</summary>
    RendererState State { get; }

    /// <summary>The most recent failure or disposal error, or null.</summary>
    Exception? LastError { get; }

    /// <summary>
    /// Raised after every state change, on the thread that made it. Diagnostics hook: handlers should be
    /// quick, must not block on lifecycle calls, and exceptions they throw are ignored.
    /// </summary>
    event EventHandler<RendererStateChangedEventArgs>? StateChanged;

    /// <summary>Allocates renderer resources. Created → Initializing → Ready.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Loads <see cref="RendererContext.EntryPath"/> and starts playback. Ready → Loading → Running.</summary>
    Task LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Pauses playback. Running → Paused; no-op when already paused.</summary>
    Task PauseAsync(CancellationToken cancellationToken = default);

    /// <summary>Resumes playback. Paused → Running; no-op when already running.</summary>
    Task ResumeAsync(CancellationToken cancellationToken = default);

    /// <summary>Adapts to a new surface size or DPI. Allowed in Ready, Running and Paused; state is unchanged.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Width, height or DPI scale is not positive.</exception>
    Task ResizeAsync(RenderSize size, CancellationToken cancellationToken = default);
}
