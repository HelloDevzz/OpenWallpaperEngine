using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using OpenWallpaperEngine.Core.Library;
using OpenWallpaperEngine.Core.Models;
using OpenWallpaperEngine.Platform.Windows.Display;

namespace OpenWallpaperEngine;

public partial class MainWindow : Window
{
    private readonly WallpaperLibraryService _libraryService = new();
    private readonly string _libraryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "OpenWallpaperEngine", "Wallpapers");

    public MainWindow()
    {
        InitializeComponent();
        Directory.CreateDirectory(_libraryPath);
        EnsureSampleWallpaper();
        LoadLibrary();
    }

    private void EnsureSampleWallpaper()
    {
        var folder = Path.Combine(_libraryPath, "sample-clock");
        Directory.CreateDirectory(folder);
        var manifestPath = Path.Combine(folder, "wallpaper.json");
        var htmlPath = Path.Combine(folder, "index.html");

        if (!File.Exists(manifestPath))
        {
            var manifest = new WallpaperManifest
            {
                Id = "sample-clock",
                Title = "Neon Clock",
                Type = "web",
                Entry = "index.html",
                Description = "A simple animated neon clock sample."
            };
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest,
                new JsonSerializerOptions { WriteIndented = true }));
        }

        if (!File.Exists(htmlPath))
        {
            File.WriteAllText(htmlPath, SampleWallpaperHtml);
        }
    }

    private void LoadLibrary()
    {
        WallpaperList.ItemsSource = _libraryService.Load(_libraryPath);
        if (WallpaperList.Items.Count > 0 && WallpaperList.SelectedItem is null)
            WallpaperList.SelectedIndex = 0;

        try
        {
            var monitorCount = MonitorEnumerator.GetMonitors().Count;
            MonitorStatus.Text = $"Detected displays: {monitorCount} • Preview mode";
        }
        catch (Exception ex)
        {
            MonitorStatus.Text = $"Display detection unavailable: {ex.Message}";
        }
    }

    private void WallpaperList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WallpaperList.SelectedItem is not WallpaperManifest item) return;
        SelectedTitle.Text = item.Title;
        SelectedDescription.Text = item.Description;
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => LoadLibrary();

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_libraryPath);
        Process.Start(new ProcessStartInfo("explorer.exe", _libraryPath) { UseShellExecute = true });
    }

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (WallpaperList.SelectedItem is not WallpaperManifest item) return;
        if (!string.Equals(item.Type, "web", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show($"Renderer '{item.Type}' is not implemented yet.", "Preview",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var window = new WallpaperPreviewWindow(item);
        window.Show();
    }

    private const string SampleWallpaperHtml = """<!doctype html>
<html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<style>
html,body{height:100%;margin:0;overflow:hidden;background:radial-gradient(circle at 20% 20%,#243b67,#090b18 65%);color:#fff;font-family:Segoe UI,sans-serif}
main{height:100%;display:grid;place-items:center;text-align:center}
#clock{font-size:clamp(54px,12vw,150px);font-weight:200;letter-spacing:.06em;text-shadow:0 0 24px #59c8ff}
small{letter-spacing:.35em;color:#9bb9df;text-transform:uppercase}
</style></head><body><main><section><div id="clock">00:00:00</div><small>OpenWallpaperEngine • Sample</small></section></main>
<script>function tick(){document.querySelector('#clock').textContent=new Date().toLocaleTimeString()}tick();setInterval(tick,250)</script>
</body></html>""";
}
