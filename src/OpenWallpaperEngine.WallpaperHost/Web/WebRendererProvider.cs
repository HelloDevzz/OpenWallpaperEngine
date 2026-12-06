using OpenWallpaperEngine.Core.Rendering;

namespace OpenWallpaperEngine.WallpaperHost.Web;

/// <summary>Creates <see cref="WebRenderer"/>s for wallpapers of type <c>web</c>.</summary>
/// <param name="environment">Shared WebView2 environment.</param>
/// <param name="surfaceResolver">Returns the host-owned window for a context (one renderer per monitor).</param>
public sealed class WebRendererProvider(
    WebViewEnvironmentProvider environment,
    Func<RendererContext, WebViewSurface> surfaceResolver) : IRendererProvider
{
    private readonly WebViewEnvironmentProvider _environment =
        environment ?? throw new ArgumentNullException(nameof(environment));

    private readonly Func<RendererContext, WebViewSurface> _surfaceResolver =
        surfaceResolver ?? throw new ArgumentNullException(nameof(surfaceResolver));

    /// <inheritdoc />
    public string WallpaperType => "web";

    /// <inheritdoc />
    public IWallpaperRenderer Create(RendererContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var surface = _surfaceResolver(context)
            ?? throw new InvalidOperationException("The host returned no surface for this wallpaper.");
        return new WebRenderer(context, surface, _environment);
    }
}
