using System.IO;
using System.Windows;
using OpenWallpaperEngine.Core.Models;

namespace OpenWallpaperEngine;

public partial class WallpaperPreviewWindow : Window
{
    private readonly WallpaperManifest _wallpaper;

    public WallpaperPreviewWindow(WallpaperManifest wallpaper)
    {
        InitializeComponent();
        _wallpaper = wallpaper;
        Title = $"Preview — {_wallpaper.Title}";
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await Browser.EnsureCoreWebView2Async();
            Browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
            Browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            Browser.CoreWebView2.Settings.IsStatusBarEnabled = false;
            Browser.CoreWebView2.Settings.AreHostObjectsAllowed = false;
            Browser.CoreWebView2.Settings.IsZoomControlEnabled = false;
            Browser.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;
            Browser.CoreWebView2.NavigationStarting += (_, args) =>
            {
                // Keep the preview inside the selected wallpaper folder.
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) ||
                    !uri.IsFile ||
                    !Path.GetFullPath(uri.LocalPath).StartsWith(
                        Path.GetFullPath(_wallpaper.FolderPath) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                {
                    args.Cancel = true;
                }
            };
            Browser.Source = new Uri(_wallpaper.EntryPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not initialize WebView2: {ex.Message}",
                "Preview error", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
        }
    }
}
