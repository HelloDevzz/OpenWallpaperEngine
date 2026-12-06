using System.Windows;
using System.Windows.Threading;
using OpenWallpaperEngine.WallpaperHost.Hosting;

namespace OpenWallpaperEngine;

/// <summary>
/// Offers force exit from its own thread when the UI thread stops responding during shutdown,
/// for example while WebView2 blocks it in a synchronous call. Never exits without the user's Yes.
/// </summary>
internal static class ShutdownWatchdog
{
    private static readonly TimeSpan HangThreshold = TimeSpan.FromSeconds(5);

    /// <summary>Starts watching. Call once, when shutdown begins; the thread ends with the process.</summary>
    public static void Start(App app, Dispatcher ui) =>
        new Thread(() => Watch(app, ui)) { IsBackground = true, Name = "Shutdown watchdog" }.Start();

    private static void Watch(App app, Dispatcher ui)
    {
        // Same delay as the coordinator's warning, which cannot reach a blocked UI thread.
        var delay = new ShutdownOptions().WarningDelay;
        Thread.Sleep(delay);
        while (!app.IsExiting)
        {
            var ping = ui.InvokeAsync(static () => { }, DispatcherPriority.Send);
            DispatcherOperationStatus status;
            try
            {
                status = ping.Wait(HangThreshold);
            }
            catch (OperationCanceledException)
            {
                status = DispatcherOperationStatus.Aborted; // WPF throws, rather than returns, once the dispatcher has shut down.
            }

            switch (status)
            {
                case DispatcherOperationStatus.Completed:
                    Thread.Sleep(TimeSpan.FromSeconds(1)); // Responsive: the window's own Force exit button works.
                    continue;
                case DispatcherOperationStatus.Aborted:
                    return; // The dispatcher has shut down, so the app is exiting: nothing to ask.
            }

            // Pending or Executing after the threshold: the UI thread is blocked.
            if (app.ConfirmForceExit(Ask))
                Environment.Exit(1); // The UI thread is blocked, so Application.Shutdown cannot run.
            Thread.Sleep(delay); // After No, ask again only if the UI is still blocked later.
        }
    }

    private static MessageBoxResult Ask() => MessageBox.Show(
        $"OpenWallpaperEngine is not responding while wallpapers close. Exit without waiting? {App.ForceExitWarning}",
        App.ForceExitTitle, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
    // No owner: the app's windows are frozen. Not DefaultDesktopOnly: csrss would own that box and it outlives the app.
}
