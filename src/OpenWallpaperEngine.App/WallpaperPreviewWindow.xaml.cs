using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using OpenWallpaperEngine.Core.Models;
using OpenWallpaperEngine.Core.Rendering;
using OpenWallpaperEngine.Platform.Windows.Display;
using OpenWallpaperEngine.Platform.Windows.Windowing;
using OpenWallpaperEngine.WallpaperHost.Hosting;
using OpenWallpaperEngine.WallpaperHost.Web;

namespace OpenWallpaperEngine;

/// <summary>
/// A normal window on the chosen monitor that hosts one web renderer. The renderer is always disposed before
/// the window is destroyed. Not attached to the desktop.
/// </summary>
public partial class WallpaperPreviewWindow : Window
{
    private readonly WallpaperManifest _wallpaper;
    private readonly MonitorDescriptor _monitor;
    private readonly CancellationTokenSource _closing = new();
    private Task _start = Task.CompletedTask;
    private IWallpaperRenderer? _renderer;
    private bool _stopping;
    private bool _canClose;

    /// <param name="wallpaper">An accepted package from the library loader.</param>
    /// <param name="monitor">Where to place the window.</param>
    /// <param name="dipsPerPixel">WPF units per physical pixel, used to place the window on <paramref name="monitor"/>.</param>
    public WallpaperPreviewWindow(WallpaperManifest wallpaper, MonitorDescriptor monitor, double dipsPerPixel)
    {
        InitializeComponent();
        _wallpaper = wallpaper;
        _monitor = monitor;
        Title = $"Preview — {wallpaper.Title}";
        Left = (monitor.Left + 40) * dipsPerPixel;
        Top = (monitor.Top + 40) * dipsPerPixel;
        Loaded += (_, _) => _start = StartAsync();
        SizeChanged += async (_, _) => await ResizeToClientAsync();
    }

    private nint Handle => new WindowInteropHelper(this).Handle;

    private async Task StartAsync()
    {
        try
        {
            var monitor = new MonitorInfo(_monitor.DeviceName, _monitor.Left, _monitor.Top, _monitor.Width, _monitor.Height,
                NativeWindow.GetDpiScale(Handle), _monitor.IsPrimary);
            var context = new RendererContext(_wallpaper, monitor);
            App.Current.LendSurface(context, new WebViewSurface(Handle, SynchronizationContext.Current!));
            var renderer = await App.Current.Sessions.StartAsync(context, _closing.Token);
            _renderer = renderer;
            renderer.StateChanged += OnRendererStateChanged;
            if (renderer.State == RendererState.Failed)
                OnRendererFailed();
            else
                await ResizeToClientAsync();
        }
        catch (Exception ex)
        {
            if (_closing.IsCancellationRequested || App.Current.Coordinator.State != ShutdownState.Running)
                return; // Closed or exiting while starting; the session host already cleaned up.
            // Only these messages are known to contain no paths or package content.
            var message = ex is WebRendererException or NotSupportedException ? ex.Message : "The wallpaper could not be started.";
            MessageBox.Show(this, message, "Preview error", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
        }
    }

    private async Task ResizeToClientAsync()
    {
        if (_renderer is not { State: RendererState.Running or RendererState.Paused } renderer)
            return;
        // Raw client pixels and the window's own DPI, the units the controller's bounds use.
        if (!NativeWindow.TryGetClientSize(Handle, out var width, out var height))
            return;
        var scale = NativeWindow.GetDpiScale(Handle);
        if (scale <= 0)
            return;
        try
        {
            await renderer.ResizeAsync(new RenderSize(width, height, scale));
        }
        catch (Exception)
        {
            // A failure moves the renderer to Failed and is handled through StateChanged.
        }
    }

    /// <inheritdoc />
    protected override async void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (_renderer is not { } renderer)
            return;
        try
        {
            if (WindowState == WindowState.Minimized)
                await renderer.PauseAsync();
            else
                await renderer.ResumeAsync();
        }
        catch (Exception)
        {
            // Disposed while switching, or failed: StateChanged and Closing handle both.
        }
    }

    private void OnRendererStateChanged(object? sender, RendererStateChangedEventArgs e)
    {
        if (e.Current == RendererState.Failed)
            Dispatcher.InvokeAsync(OnRendererFailed);
    }

    private void OnRendererFailed()
    {
        if (_stopping || App.Current.Coordinator.State != ShutdownState.Running)
            return; // Already closing, or app shutdown is disposing it.
        MessageBox.Show(this, "The wallpaper stopped because its renderer failed.", "Preview error",
            MessageBoxButton.OK, MessageBoxImage.Error);
        Close();
    }

    /// <inheritdoc />
    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_canClose || App.Current.IsExiting)
            return; // Renderer already stopped, or app shutdown disposed every renderer.
        e.Cancel = true;
        if (_stopping)
            return; // A stop from an earlier close request is still running.
        _stopping = true;
        _closing.Cancel();
        await _start; // Never throws; a cancelled start stops its own renderer.
        if (_renderer is { } renderer)
        {
            renderer.StateChanged -= OnRendererStateChanged;
            await App.Current.Sessions.StopAsync(renderer);
        }

        _canClose = true;
        Close();
    }
}
