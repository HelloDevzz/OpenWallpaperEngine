using OpenWallpaperEngine.Core.Models;
using OpenWallpaperEngine.Core.Rendering;

namespace OpenWallpaperEngine.Core.Tests.Rendering;

/// <summary>Renderer whose hooks record calls and run a test-supplied behaviour.</summary>
internal sealed class FakeRenderer : WallpaperRendererBase
{
    private int _active;

    public FakeRenderer(RendererContext? context = null) : base(context ?? CreateContext())
    {
        StateChanged += (_, e) => { lock (Transitions) Transitions.Add(e); };
    }

    /// <summary>Hook names in call order: Initialize, Load, Pause, Resume, Resize, Dispose.</summary>
    public List<string> Calls { get; } = [];

    public List<RendererStateChangedEventArgs> Transitions { get; } = [];

    /// <summary>Runs inside each hook; receives the hook name and the token the base passed in.</summary>
    public Func<string, CancellationToken, Task>? Behavior { get; set; }

    public RenderSize? LastSize { get; private set; }

    /// <summary>Highest number of hooks seen running at once.</summary>
    public int MaxConcurrency { get; private set; }

    public RendererState[] StatesSeen
    {
        get { lock (Transitions) return Transitions.Select(t => t.Current).ToArray(); }
    }

    public static RendererContext CreateContext(string type = "web") => new(
        new WallpaperManifest { Id = "fake", Title = "Fake", Type = type, Entry = "index.html", EntryPath = @"C:\fake\index.html" },
        new MonitorInfo("DISPLAY1", 0, 0, 1920, 1080, 1.0, IsPrimary: true));

    /// <summary>Exposes the protected failure report to tests.</summary>
    public Task ReportFailure(Exception error) => ReportFailureAsync(error);

    protected override Task OnInitializeAsync(CancellationToken cancellationToken) => Run("Initialize", cancellationToken);

    protected override Task OnLoadAsync(CancellationToken cancellationToken) => Run("Load", cancellationToken);

    protected override Task OnPauseAsync(CancellationToken cancellationToken) => Run("Pause", cancellationToken);

    protected override Task OnResumeAsync(CancellationToken cancellationToken) => Run("Resume", cancellationToken);

    protected override Task OnResizeAsync(RenderSize size, CancellationToken cancellationToken)
    {
        LastSize = size;
        return Run("Resize", cancellationToken);
    }

    protected override async ValueTask OnDisposeAsync() => await Run("Dispose", CancellationToken.None);

    private async Task Run(string name, CancellationToken cancellationToken)
    {
        lock (Calls)
            Calls.Add(name);
        var active = Interlocked.Increment(ref _active);
        MaxConcurrency = Math.Max(MaxConcurrency, active);
        try
        {
            if (Behavior is not null)
                await Behavior(name, cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }
}
