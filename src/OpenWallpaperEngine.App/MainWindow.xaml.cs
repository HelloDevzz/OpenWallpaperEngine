using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OpenWallpaperEngine.Core.Library;
using OpenWallpaperEngine.Core.Models;
using OpenWallpaperEngine.Platform.Windows.Display;
using OpenWallpaperEngine.WallpaperHost.Hosting;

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
        App.Current.Coordinator.Warning += (_, _) => Dispatcher.InvokeAsync(ShowForceExit);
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
            var monitors = MonitorEnumerator.GetMonitors();
            MonitorPicker.ItemsSource = monitors;
            MonitorPicker.SelectedItem = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
            MonitorStatus.Text = $"Detected displays: {monitors.Count} • Preview mode";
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

        if (MonitorPicker.SelectedItem is not MonitorDescriptor monitor)
        {
            MessageBox.Show("No display is available for the preview.", "Preview",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var window = new WallpaperPreviewWindow(item, monitor, 1 / VisualTreeHelper.GetDpi(this).DpiScaleX);
        window.Show();
    }

    /// <summary>Disposes every renderer and waits for WebView2 before the app exits. Never times out on its own.</summary>
    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (App.Current.IsExiting)
            return;
        e.Cancel = true;
        if (App.Current.Coordinator.State != ShutdownState.Running)
            return; // Shutdown already running.
        IsEnabled = false;
        MonitorStatus.Text = "Closing wallpapers…";
        ShutdownWatchdog.Start(App.Current, Dispatcher);
        var report = await App.Current.Coordinator.ShutdownAsync();
        if (report.State == ShutdownState.ForcedExit)
            return; // The user already chose to exit.
        App.Current.IsExiting = true;
        Application.Current.Shutdown();
    }

    private void ShowForceExit()
    {
        if (App.Current.IsExiting)
            return;
        MonitorStatus.Text = "Wallpapers are taking longer than expected to close. Still waiting…";
        IsEnabled = true; // Only the force-exit button is useful now; closing again is ignored while waiting.
        ForceExitButton.Visibility = Visibility.Visible;
    }

    private void ForceExit_Click(object sender, RoutedEventArgs e)
    {
        if (App.Current.ConfirmForceExit(() => MessageBox.Show(this,
                $"Exit without waiting for wallpapers to close? {App.ForceExitWarning}",
                App.ForceExitTitle, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)))
            Application.Current.Shutdown(1);
    }
}
