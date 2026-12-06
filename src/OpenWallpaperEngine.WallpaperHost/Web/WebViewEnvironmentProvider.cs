using Microsoft.Web.WebView2.Core;

namespace OpenWallpaperEngine.WallpaperHost.Web;

/// <summary>
/// Owns the one <see cref="CoreWebView2Environment"/> of a user data folder and tracks every WebView2 object
/// still being created or not yet closed, so shutdown can wait for them before the UI thread stops.
/// </summary>
/// <remarks>Use from the UI thread that hosts the web renderers.</remarks>
public sealed class WebViewEnvironmentProvider
{
    // Monitor, not System.Threading.Lock: environment creation starts synchronously inside the lock and re-enters it.
    private readonly object _sync = new();
    private Generation? _current;
    private int _pending;
    private TaskCompletionSource _idle = Completed();

    /// <summary>Creates a provider for <paramref name="userDataFolder"/>.</summary>
    /// <exception cref="ArgumentException">The folder is not a full path.</exception>
    public WebViewEnvironmentProvider(string userDataFolder, WebResourceLimits? limits = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userDataFolder);
        if (!Path.IsPathFullyQualified(userDataFolder))
            throw new ArgumentException("The user data folder must be a full path.", nameof(userDataFolder));
        Limits = limits ?? WebResourceLimits.Default;
        Limits.Validate();
        UserDataFolder = Path.GetFullPath(userDataFolder);
        GlobalBudget = ResourceBudget.Global(Limits);
    }

    /// <summary><c>%LOCALAPPDATA%\OpenWallpaperEngine\WebView2</c>: writable even when the app is installed read-only.</summary>
    public static string DefaultUserDataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenWallpaperEngine", "WebView2");

    /// <summary>Identifies this provider's environment; part of a profile's identity.</summary>
    public Guid EnvironmentId { get; } = Guid.NewGuid();

    /// <summary>The WebView2 user data folder.</summary>
    public string UserDataFolder { get; }

    /// <summary>Request limits shared by all renderers of this provider.</summary>
    public WebResourceLimits Limits { get; }

    /// <summary>
    /// Environments and controllers being created, plus created controllers not yet closed. Shutdown may stop
    /// the UI thread only when this is zero.
    /// </summary>
    public int PendingCreations
    {
        get { lock (_sync) return _pending; }
    }

    internal ResourceBudget GlobalBudget { get; }

    /// <summary>Test seam: awaited after a controller is created and before it is returned, to hold creation open.</summary>
    internal Func<Task>? AfterControllerCreated { get; set; }

    internal CoreWebView2Environment? CurrentEnvironment
    {
        get
        {
            lock (_sync)
                return _current?.Environment is { IsCompletedSuccessfully: true } task ? task.Result : null;
        }
    }

    /// <summary>Completes when <see cref="PendingCreations"/> reaches zero.</summary>
    public Task WaitForNoPendingCreationsAsync()
    {
        lock (_sync)
            return _idle.Task;
    }

    /// <summary>
    /// Waits for the browser process of the current environment to exit. True if it exited (or none was
    /// started), false on timeout. Call after every controller is closed.
    /// </summary>
    public async Task<bool> WaitForBrowserExitAsync(TimeSpan timeout)
    {
        Generation? generation;
        lock (_sync)
            generation = _current;
        if (generation is null)
            return true;

        try
        {
            await generation.Environment;
        }
        catch (Exception)
        {
            return true; // Creation failed, so no browser process is running for it.
        }

        try
        {
            await generation.Exited.Task.WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Returns the shared environment, creating it once. Creation cannot be cancelled.</summary>
    internal Task<CoreWebView2Environment> GetEnvironmentAsync()
    {
        lock (_sync)
        {
            if (_current is null || _current.Environment.IsFaulted || _current.Environment.IsCanceled)
                _current = new Generation(this);
            return _current.Environment;
        }
    }

    /// <summary>
    /// Creates a controller in <paramref name="parentWindow"/>. Always runs to completion (the SDK offers no
    /// cancellation). The controller counts as pending until <see cref="CloseController"/>.
    /// </summary>
    internal async Task<CoreWebView2Controller> CreateControllerAsync(nint parentWindow)
    {
        var environment = await GetEnvironmentAsync();
        BeginCreation();
        CoreWebView2Controller controller;
        try
        {
            controller = await environment.CreateCoreWebView2ControllerAsync(parentWindow);
        }
        catch
        {
            EndCreation();
            throw;
        }

        if (AfterControllerCreated is { } hold)
            await hold();
        return controller;
    }

    /// <summary>Closes a controller from <see cref="CreateControllerAsync"/>. Call exactly once per controller.</summary>
    internal void CloseController(CoreWebView2Controller controller)
    {
        try
        {
            controller.Close();
        }
        finally
        {
            EndCreation();
        }
    }

    private void BeginCreation()
    {
        lock (_sync)
        {
            if (_pending++ == 0)
                _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void EndCreation()
    {
        lock (_sync)
        {
            if (--_pending == 0)
                _idle.TrySetResult();
        }
    }

    private static TaskCompletionSource Completed()
    {
        var source = new TaskCompletionSource();
        source.SetResult();
        return source;
    }

    /// <summary>One environment and its browser process lifetime.</summary>
    private sealed class Generation
    {
        public Generation(WebViewEnvironmentProvider owner) => Environment = CreateAsync(owner);

        public Task<CoreWebView2Environment> Environment { get; }

        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task<CoreWebView2Environment> CreateAsync(WebViewEnvironmentProvider owner)
        {
            owner.BeginCreation();
            try
            {
                Directory.CreateDirectory(owner.UserDataFolder);
                var environment = await CoreWebView2Environment.CreateAsync(null, owner.UserDataFolder, null);
                environment.BrowserProcessExited += (_, _) =>
                {
                    Exited.TrySetResult();
                    // A new renderer after the browser process exits needs a fresh environment.
                    lock (owner._sync)
                    {
                        if (owner._current == this)
                            owner._current = null;
                    }
                };
                return environment;
            }
            finally
            {
                owner.EndCreation();
            }
        }
    }
}
