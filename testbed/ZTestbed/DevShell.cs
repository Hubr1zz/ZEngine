using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Tools;

namespace ZTestbed;

/// <summary>
/// What development adds to a window run (<see cref="WindowRun"/>): the tool UI (F1, development builds only; not in
/// screenshots) with the feedback panel that the toolbar's 记录反馈 button and F9 open, the 天气, 流式格子 and navigation
/// panels, hot reload of shaders and code (development builds: <see cref="HotReloadHost"/>; Release keeps params,
/// palette and scene text reload only), and UI scripts (<see cref="UiScript"/>) that drive the window for verification.
/// </summary>
internal sealed class DevShell : WindowShell
{
    private WindowContext _context = null!;
    private ToolsHost? _tools;
    private UiScript? _script;
    private StreamView? _streamView;
    private Readback? _uiReadback;
    private string? _uiShot;
    private WeatherTool? _weather;
#if DEBUG
    private readonly Options _options;
    private HotReloadHost _hot = null!;
    private bool _restarting;
#endif

    public DevShell(Options options)
    {
#if DEBUG
        _options = options;
#endif
    }

    public override bool Automated => _script != null;

    public override void BeforeRenderer(string? root)
    {
#if DEBUG
        HotReloadHost.UseShaderSources(root);
#endif
    }

    public override void Attach(WindowContext context)
    {
        _context = context;
        var renderer = context.Renderer;
        var settings = context.Settings;
        var session = context.Session;
        if (ToolsHost.IsAvailable)
            _tools = new ToolsHost(context.Window, context.Gpu, context.Target.Format, Console.Out);
        if (_tools != null)
            renderer.Overlay = _tools.Overlay;
        if (context.ParamsPath != null)
            _tools?.AddParams(context.ParamsPath, context.Params, context.ApplyParams);
        if (_tools != null)
            _tools.FeedbackEnabled = session != null;
        if (TestContent.ThemePath(context.Root) is { } theme)
            _tools?.WatchTheme(theme);
        if (_tools != null)
            _weather = new WeatherTool(_tools, settings, context.Atmosphere, ContentPaths.LoadWeatherRates(context.Root, context.Game));
        if (context.Stream != null)
            _streamView = new StreamView(context.Stream);
#if DEBUG
        _hot = new HotReloadHost(context.OutDirectory, context.Root, renderer, context.Params, context.ApplyParams);
        if (session != null)
            session.PlayerInput.Reloaded = _hot.InputMapReloaded;
        _tools?.SetHotReload(_hot.Journal, _hot.RestartTooltip(session != null));
        if (_options.UiGallery)
            _tools?.OpenGallery();
        if (_options.Resume != null)
            _hot.Resume(_options.Resume, session);
#endif
        _script = UiScript.FromEnvironment();
    }

    public override string? BeginFrame(int frame, double runSeconds, GameMenu? menu) => _script?.Run(frame, runSeconds, _context.Window, _tools, menu);

    public override bool QuitRequested => _script is { Quit: true };

    public override void PalettesReloaded(PaletteSource palettes)
    {
#if DEBUG
        _hot.PalettesReloaded(palettes);
#endif
    }

    public override void Poll()
    {
#if DEBUG
        _hot.Poll();
#endif
    }

    public override bool Update(double seconds, CameraPose camera)
    {
        var session = _context.Session;
        _tools?.Update(seconds);
#if DEBUG
        if (_tools != null && _tools.TakeRestartRequest() && _hot.Restart(camera, session))
        {
            _restarting = true;
            return true;
        }
#endif
        _weather?.Update(_context.Renderer, session, seconds);
        return false;
    }

    public override bool HoldsInput => _tools is { FeedbackOpen: true };

    public override bool AfterSimulation() => _tools != null && _tools.TakeFeedbackRequest();

    // UI script screenshot with the tool UI: the frame as shown. Without the tool UI the loop takes it.
    public override bool BeforeRender(string? shot)
    {
        _uiShot = shot;
        if (shot == null || _tools == null)
            return false;
        _tools.Capture = _uiReadback = Resized(_uiReadback, _context.Gpu, _context.Target);
        return true;
    }

    public override void AfterRender(CameraPose view, bool rendered)
    {
        if (_tools == null)
            return;
        var session = _context.Session;
        _streamView?.Show(_tools.Stream, view, session?.World, _context.Game);
        NavView.Show(_tools.Nav, session?.World, _context.Game);
        if (_tools.Capture == null)
            return;
        _tools.Capture = null;
        if (!rendered || _uiShot == null)
            return;
        _uiReadback!.Read(_context.Target.IsBgra);
        var path = Path.Combine(_context.OutDirectory, _uiShot);
        PngWriter.Write(path, _uiReadback.Width, _uiReadback.Height, _uiReadback.Pixels);
        Console.WriteLine($"ui-script: captured {path}");
    }

    public override bool ShowFeedback(SavedFeedback saved, Readback? frame)
    {
        if (_tools == null)
            return false;
        var entry = saved.Entry;
        var data = new FeedbackPanelData(saved.Directory, entry.Tick, entry.PlayerPosition, entry.Commit, entry.CommitDirty, frame?.Width ?? 0, frame?.Height ?? 0, frame?.Pixels);
        _tools.OpenFeedback(data, note => PlaySession.WriteNote(saved.Directory, note));
        Console.WriteLine($"feedback: panel open at tick {entry.Tick}");
        return true;
    }

    public override void UiReloaded(string path, string? error)
    {
#if DEBUG
        _hot.UiReloaded(path, error);
#endif
    }

    public override void Closing()
    {
        _uiReadback?.Dispose();
#if DEBUG
        if (!_restarting)
            _hot.Quit();
#endif
        _tools?.Dispose();
    }

    public override bool Failed => _script is { Failures: > 0 };

    private static Readback Resized(Readback? readback, GpuDevice gpu, RenderTarget target)
    {
        if (readback != null && readback.Width == target.Width && readback.Height == target.Height)
            return readback;
        readback?.Dispose();
        return new Readback(gpu, target.Width, target.Height);
    }
}
