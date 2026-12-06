namespace OpenWallpaperEngine.WallpaperHost.Web;

/// <summary>
/// A window the host lends to one web renderer. The host creates, owns and destroys the window; the renderer
/// only places its WebView2 controller inside it and never destroys it.
/// </summary>
/// <param name="Handle">The parent window handle.</param>
/// <param name="UiContext">Synchronization context of the thread that created the window. All WebView2 work runs there.</param>
/// <remarks>
/// The host must dispose the renderer before destroying the window, and must keep the UI thread pumping
/// (never block it waiting for a renderer call) until disposal completes.
/// </remarks>
public sealed record WebViewSurface(nint Handle, SynchronizationContext UiContext);

/// <summary>A web renderer failure. Messages never contain file paths or manifest values.</summary>
public sealed class WebRendererException : Exception
{
    /// <summary>Creates the exception.</summary>
    public WebRendererException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception with an inner cause.</summary>
    public WebRendererException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
