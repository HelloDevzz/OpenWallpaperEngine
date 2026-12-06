namespace OpenWallpaperEngine.Core.Rendering;

/// <summary>Creates renderers for one wallpaper type. Register one per type with the factory.</summary>
public interface IRendererProvider
{
    /// <summary>The manifest type this provider handles, such as "web". Compared case-insensitively.</summary>
    string WallpaperType { get; }

    /// <summary>Creates a new renderer in the <see cref="RendererState.Created"/> state.</summary>
    IWallpaperRenderer Create(RendererContext context);
}

/// <summary>Chooses and creates the renderer for a wallpaper type.</summary>
public interface IRendererFactory
{
    /// <summary>True if a renderer is registered for <paramref name="wallpaperType"/>.</summary>
    bool IsSupported(string? wallpaperType);

    /// <summary>Creates a renderer for <see cref="RendererContext.WallpaperType"/>.</summary>
    /// <exception cref="NotSupportedException">No renderer is registered for the type.</exception>
    IWallpaperRenderer Create(RendererContext context);
}

/// <summary>
/// <see cref="IRendererFactory"/> backed by registered <see cref="IRendererProvider"/>s. Works with any
/// dependency-injection container that can inject <c>IEnumerable&lt;IRendererProvider&gt;</c>; adding a
/// renderer means registering one more provider. Immutable and thread-safe after construction.
/// </summary>
public sealed class RendererFactory : IRendererFactory
{
    private readonly Dictionary<string, IRendererProvider> _providers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates a factory from the given providers.</summary>
    /// <exception cref="ArgumentException">A provider is null, has no type, or duplicates another's type.</exception>
    public RendererFactory(IEnumerable<IRendererProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        foreach (var provider in providers)
        {
            if (provider is null)
                throw new ArgumentException("Renderer providers must not be null.", nameof(providers));
            if (string.IsNullOrWhiteSpace(provider.WallpaperType))
                throw new ArgumentException("A renderer provider has no wallpaper type.", nameof(providers));
            if (!_providers.TryAdd(provider.WallpaperType, provider))
            {
                throw new ArgumentException(
                    $"More than one renderer provider is registered for type '{provider.WallpaperType}'.",
                    nameof(providers));
            }
        }
    }

    /// <summary>Registered wallpaper types.</summary>
    public IReadOnlyCollection<string> SupportedTypes => _providers.Keys;

    /// <inheritdoc />
    public bool IsSupported(string? wallpaperType) =>
        wallpaperType is not null && _providers.ContainsKey(wallpaperType);

    /// <inheritdoc />
    public IWallpaperRenderer Create(RendererContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        // The type comes from an untrusted manifest, so it is not echoed in the message.
        if (!_providers.TryGetValue(context.WallpaperType, out var provider))
            throw new NotSupportedException("No renderer is registered for this wallpaper type.");

        return provider.Create(context)
            ?? throw new InvalidOperationException("The renderer provider returned null.");
    }
}
