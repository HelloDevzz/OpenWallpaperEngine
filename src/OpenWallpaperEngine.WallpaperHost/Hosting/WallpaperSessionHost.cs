using OpenWallpaperEngine.Core.Rendering;

namespace OpenWallpaperEngine.WallpaperHost.Hosting;

/// <summary>
/// Starts and stops the application's renderers: creates them through an <see cref="IRendererFactory"/>,
/// registers them with the <see cref="ShutdownCoordinator"/>, and never leaves a failed start running.
/// </summary>
/// <remarks>Call from the UI thread that owns the renderer windows, and await without blocking it.</remarks>
public sealed class WallpaperSessionHost
{
    private readonly IRendererFactory _factory;
    private readonly ShutdownCoordinator _coordinator;

    /// <summary>Creates a host that uses <paramref name="factory"/> and reports to <paramref name="coordinator"/>.</summary>
    public WallpaperSessionHost(IRendererFactory factory, ShutdownCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(coordinator);
        _factory = factory;
        _coordinator = coordinator;
    }

    /// <summary>Creates, initializes and loads a renderer for <paramref name="context"/>. Returns it Running.</summary>
    /// <exception cref="NotSupportedException">No renderer is registered for the wallpaper type.</exception>
    /// <exception cref="InvalidOperationException">Application shutdown has started.</exception>
    /// <remarks>On any failure or cancellation the renderer is disposed and unregistered before the exception is rethrown.</remarks>
    public async Task<IWallpaperRenderer> StartAsync(RendererContext context, CancellationToken cancellationToken = default)
    {
        var renderer = _factory.Create(context);
        if (!_coordinator.TryRegister(renderer))
        {
            await renderer.DisposeAsync();
            throw new InvalidOperationException("The application is shutting down.");
        }

        try
        {
            await renderer.InitializeAsync(cancellationToken);
            await renderer.LoadAsync(cancellationToken);
            return renderer;
        }
        catch
        {
            await StopAsync(renderer);
            throw;
        }
    }

    /// <summary>Disposes and unregisters <paramref name="renderer"/>. Safe to call more than once and during shutdown.</summary>
    public async Task StopAsync(IWallpaperRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        await renderer.DisposeAsync();
        _coordinator.Unregister(renderer);
    }
}
