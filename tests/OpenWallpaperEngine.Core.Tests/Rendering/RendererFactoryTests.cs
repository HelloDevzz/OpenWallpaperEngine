using OpenWallpaperEngine.Core.Library;
using OpenWallpaperEngine.Core.Models;
using OpenWallpaperEngine.Core.Rendering;
using Xunit;

namespace OpenWallpaperEngine.Core.Tests.Rendering;

public sealed class RendererFactoryTests
{
    private sealed class FakeProvider(string type, Func<RendererContext, IWallpaperRenderer?>? create = null)
        : IRendererProvider
    {
        public string WallpaperType { get; } = type;
        public List<RendererContext> Contexts { get; } = [];

        public IWallpaperRenderer Create(RendererContext context)
        {
            Contexts.Add(context);
            return create is null ? new FakeRenderer(context) : create(context)!;
        }
    }

    // ---- Factory selection ----

    [Theory]
    [InlineData("web")]
    [InlineData("WEB")]
    [InlineData("Web")]
    public void Create_SelectsProviderByTypeCaseInsensitively(string type)
    {
        var web = new FakeProvider("web");
        var video = new FakeProvider("video");
        var factory = new RendererFactory([video, web]);
        var context = FakeRenderer.CreateContext(type);

        var renderer = factory.Create(context);

        Assert.Same(context, Assert.Single(web.Contexts));
        Assert.Empty(video.Contexts);
        Assert.Same(context, renderer.Context);
        Assert.Equal(RendererState.Created, renderer.State);
    }

    [Fact]
    public void Create_ReturnsNewRendererEachTime()
    {
        var factory = new RendererFactory([new FakeProvider("web")]);

        Assert.NotSame(factory.Create(FakeRenderer.CreateContext()), factory.Create(FakeRenderer.CreateContext()));
    }

    [Fact]
    public void IsSupported_ReflectsRegisteredProviders()
    {
        var factory = new RendererFactory([new FakeProvider("web")]);

        Assert.True(factory.IsSupported("web"));
        Assert.True(factory.IsSupported("WEB"));
        Assert.False(factory.IsSupported("video"));
        Assert.False(factory.IsSupported(""));
        Assert.False(factory.IsSupported(null));
        Assert.Equal(["web"], factory.SupportedTypes);
    }

    // ---- Unsupported type ----

    [Fact]
    public void Create_UnsupportedTypeThrowsWithoutEchoingIt()
    {
        const string untrusted = "evil-type<script>";
        var factory = new RendererFactory([new FakeProvider("web")]);

        var ex = Assert.Throws<NotSupportedException>(() => factory.Create(FakeRenderer.CreateContext(untrusted)));

        Assert.DoesNotContain(untrusted, ex.Message);
    }

    [Fact]
    public void EmptyFactory_SupportsNothing()
    {
        var factory = new RendererFactory([]);

        Assert.False(factory.IsSupported("web"));
        Assert.Throws<NotSupportedException>(() => factory.Create(FakeRenderer.CreateContext()));
    }

    // ---- Registration errors ----

    [Fact]
    public void Constructor_RejectsDuplicateTypes()
    {
        Assert.Throws<ArgumentException>(() => new RendererFactory([new FakeProvider("web"), new FakeProvider("WEB")]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Constructor_RejectsProviderWithoutType(string type)
    {
        Assert.Throws<ArgumentException>(() => new RendererFactory([new FakeProvider(type)]));
    }

    [Fact]
    public void Constructor_RejectsNulls()
    {
        Assert.Throws<ArgumentNullException>(() => new RendererFactory(null!));
        Assert.Throws<ArgumentException>(() => new RendererFactory([null!]));
        Assert.Throws<ArgumentNullException>(() => new RendererFactory([]).Create(null!));
    }

    [Fact]
    public void Create_ProviderReturningNullThrows()
    {
        var factory = new RendererFactory([new FakeProvider("web", _ => null)]);

        Assert.Throws<InvalidOperationException>(() => factory.Create(FakeRenderer.CreateContext()));
    }

    // ---- Context ----

    [Fact]
    public void Context_CapturesEntryAndTypeAndDefaults()
    {
        var manifest = new WallpaperManifest { Type = "web", EntryPath = @"C:\lib\pkg\index.html" };
        var monitor = new MonitorInfo("DISPLAY2", -1920, 0, 1920, 1080, 1.25, IsPrimary: false);

        var context = new RendererContext(manifest, monitor);
        manifest.EntryPath = @"C:\elsewhere\evil.html";
        manifest.Type = "video";

        Assert.Equal(@"C:\lib\pkg\index.html", context.EntryPath);
        Assert.Equal("web", context.WallpaperType);
        Assert.Same(monitor, context.Monitor);
        Assert.Same(RendererOptions.Default, context.Options);
        Assert.True(context.Options.Muted);
        Assert.Null(context.Options.MaxFrameRate);
        Assert.Equal(new RenderSize(1920, 1080, 1.25), monitor.Size);
    }

    [Fact]
    public void Context_RejectsManifestThatWasNotLoaded()
    {
        var monitor = new MonitorInfo("DISPLAY1", 0, 0, 1920, 1080, 1.0, true);

        Assert.Throws<ArgumentException>(() => new RendererContext(new WallpaperManifest(), monitor));
        Assert.Throws<ArgumentNullException>(() => new RendererContext(null!, monitor));
        Assert.Throws<ArgumentNullException>(
            () => new RendererContext(new WallpaperManifest { EntryPath = @"C:\x.html" }, null!));
    }

    [Fact]
    public void Context_AcceptsManifestFromLibraryLoader()
    {
        using var temp = new TemporaryDirectory();
        temp.CreatePackage("pkg", """{ "id": "a", "title": "A", "type": "web", "entry": "index.html" }""", "index.html");
        var manifest = Assert.Single(new WallpaperLibraryService().Load(temp.Path));

        var context = new RendererContext(manifest, new MonitorInfo("DISPLAY1", 0, 0, 800, 600, 1.0, true),
            new RendererOptions { MaxFrameRate = 30, Muted = false });

        Assert.Equal(manifest.EntryPath, context.EntryPath);
        Assert.Equal(30, context.Options.MaxFrameRate);
        Assert.False(context.Options.Muted);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Options_RejectsNonPositiveFrameRate(int fps)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RendererOptions { MaxFrameRate = fps });
    }

    // ---- Architecture ----

    [Fact]
    public void Core_DoesNotReferenceUiPlatformOrBrowserAssemblies()
    {
        // Core sits at the bottom: no WPF, WinForms, WebView2 or other project of this solution.
        string[] forbiddenPrefixes =
        [
            "PresentationFramework", "PresentationCore", "WindowsBase", "System.Windows.Forms",
            "Microsoft.Web.WebView2", "OpenWallpaperEngine"
        ];
        var core = typeof(IWallpaperRenderer).Assembly;

        var references = core.GetReferencedAssemblies().Select(a => a.Name!).ToArray();

        Assert.DoesNotContain(references,
            name => forbiddenPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Core_HasNoWin32Interop()
    {
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly;

        var pinvokes = typeof(IWallpaperRenderer).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(all))
            .Where(m => m.Attributes.HasFlag(System.Reflection.MethodAttributes.PinvokeImpl))
            .Select(m => $"{m.DeclaringType}.{m.Name}");

        Assert.Empty(pinvokes);
    }
}
