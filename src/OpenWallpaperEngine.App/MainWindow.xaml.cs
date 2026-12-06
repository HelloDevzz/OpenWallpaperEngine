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
    private const string SampleWallpaperResource = "OpenWallpaperEngine.SampleWallpaper.index.html";
    private readonly WallpaperLibraryService _libraryService = new();
    private readonly string _libraryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "OpenWallpaperEngine", "Wallpapers");

    public MainWindow()
    {
        InitializeComponent();
        Directory.CreateDirectory(_libraryPath);
        EnsureSampleWallpaper();
        Loaded += async (_, _) => await LoadLibraryAsync();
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
            using var source = typeof(MainWindow).Assembly.GetManifestResourceStream(SampleWallpaperResource)
                ?? throw new InvalidOperationException($"Missing embedded resource {SampleWallpaperResource}.");
            using var target = File.Create(htmlPath);
            source.CopyTo(target);
        }
    }

    private async Task LoadLibraryAsync()
    {
        var scan = await _libraryService.ScanAsync(_libraryPath);
        WallpaperList.ItemsSource = scan.Packages;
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

        ShowScanDiagnostics(scan);
    }

    private void ShowScanDiagnostics(LibraryScanResult scan)
    {
        if (scan.LibraryError != PackageErrorCode.None)
        {
            MonitorStatus.Text += $" • {PackageLoadResult.Describe(scan.LibraryError)}";
            MonitorStatus.ToolTip = null;
            return;
        }

        MonitorStatus.Text += scan.Rejected.Count == 0 ? "" : $" • {scan.Rejected.Count} package(s) rejected (hover for details)";
        MonitorStatus.ToolTip = scan.Rejected.Count == 0
            ? null
            : string.Join(Environment.NewLine, scan.Rejected.Select(r => $"{r.PackageName}: {r.ErrorCode} — {r.ErrorMessage}"));
    }

    private void WallpaperList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WallpaperList.SelectedItem is not WallpaperManifest item) return;
        SelectedTitle.Text = item.Title;
        SelectedDescription.Text = item.Description;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadLibraryAsync();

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
}
