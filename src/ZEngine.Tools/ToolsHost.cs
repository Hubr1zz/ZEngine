using System.Numerics;
using Hexa.NET.ImGui;
using SDL;
using ZEngine.Core;
#if DEBUG
using ZEngine.Core.HotReload;
#endif
using ZEngine.Platform;
using ZEngine.Render;
using ZEngine.Tools.Kit;
using ZEngine.WebGPU;

namespace ZEngine.Tools;

/// <summary>What fills the view instead of the toolbar (the level editor); see <see cref="ToolsHost.SetShell"/>.</summary>
public interface IToolsShell
{
    /// <summary>Draws this frame's UI.</summary>
    void Draw(Ui ui);
}

/// <summary>
/// Developer tool UI of a window run (D12): one ImGui context, the SDL3 input glue, the wgpu overlay renderer, a small
/// toolbar (top left) and the panels, all drawn with the UI kit (<see cref="Ui"/>). F1 shows or hides everything. While
/// ImGui uses the mouse or keyboard the window's camera and play input are held back (<see cref="Window.MouseCaptured"/>,
/// <see cref="Window.KeyboardCaptured"/>). In play mode the toolbar has the 记录反馈 button and the host opens the feedback
/// panel (<see cref="OpenFeedback"/>), a modal that takes all input and shows even while the rest is hidden with F1.
/// </summary>
/// <example>
/// Per frame, after <see cref="Window.PumpEvents"/>: <see cref="Update"/>, then <c>renderer.Render(...)</c>, which draws
/// the UI through <see cref="Overlay"/> (set once as <c>renderer.Overlay</c>).
/// </example>
public sealed unsafe class ToolsHost : IDisposable
{
    /// <summary>Distance in points from the top of the view to panels below the toolbar.</summary>
    internal const float BelowToolbar = 46f;

    private readonly Window _window;
    private readonly TextWriter _log;
    private readonly ImGuiPlatform _platform;
    private readonly ImGuiRenderer _renderer;
    private readonly Ui _ui;
    private readonly TuningPanel _tuning;
    private readonly FeedbackPanel _feedback;
    private ImGuiContextPtr _context;
    private ThemeWatcher? _themeWatcher;
    private float? _scaleOverride;
    private bool _visible = true;
    private bool _feedbackRequested;
    private IToolsShell? _shell;
#if DEBUG
    private readonly GalleryPanel _gallery = new();
    private HotReloadJournal? _journal;
    private HotReloadPanel? _hotReload;
#endif

    /// <summary>
    /// True in Debug (development) builds, false in Release, so the Native AOT publish (Release) has no tool UI
    /// (<c>引擎内表现设计.md</c> 第 9 条). Not <c>RuntimeFeature.IsDynamicCodeSupported</c>: projects with PublishAot
    /// report false there even in JIT runs.
    /// </summary>
#if DEBUG
    public static bool IsAvailable => true;
#else
    public static bool IsAvailable => false;
#endif

    public ToolsHost(Window window, GpuDevice gpu, WGPUTextureFormat targetFormat, TextWriter log)
    {
        _window = window;
        _log = log;
        _context = ImGuiSetup.CreateContext(UiTheme.Default, ImGuiPlatform.ContentScale(window.Handle), log, out _ui);
        _platform = new ImGuiPlatform(window.Handle);
        _renderer = new ImGuiRenderer(gpu, targetFormat);
        _tuning = new TuningPanel(log);
        _feedback = new FeedbackPanel(_renderer);
        window.EventObserver = OnEvent;
    }

    /// <summary>Shows the 记录反馈 button in the toolbar (play mode).</summary>
    public bool FeedbackEnabled { get; set; }

    /// <summary>The 天气 panel (rain wetness); the host feeds it plain values each frame.</summary>
    public WeatherPanel Weather { get; } = new();

    /// <summary>The 大气 panel; without <see cref="AtmospherePanel.Use"/> it has no button.</summary>
    public AtmospherePanel Atmosphere { get; } = new();

    /// <summary>Shares of the atmosphere profiles a panel wants the picture to have, or null. Hidden panels want none.</summary>
    public Vector4? AtmosphereWeights => _visible ? Atmosphere.Weights ?? Weather.Weights : null;

    /// <summary>The 流式格子 view (streamed worlds); the host feeds it plain values each frame.</summary>
    public StreamPanel Stream { get; } = new();

    /// <summary>导航 view: the host fills it every frame.</summary>
    public NavPanel Nav { get; } = new();

    /// <summary>The level editor takes over the window: it draws the whole view instead of the toolbar, with panels that dock.</summary>
    /// <param name="layout">Panel layout of an earlier run (<see cref="TakeLayout"/>), or null.</param>
    public void SetShell(IToolsShell shell, string? layout)
    {
        ImGui.SetCurrentContext(_context);
        _shell = shell;
        _ui.EnableDocking(layout);
    }

    /// <summary>The panel layout as text when the human changed it since the last call, else null; the host keeps it in a local file.</summary>
    public string? TakeLayout()
    {
        ImGui.SetCurrentContext(_context);
        return _ui.TakeLayout();
    }

    /// <summary>True while a menu, dialog or text field uses the keys, so Esc and shortcuts are not for the host.</summary>
    public bool HasKeys => _window.KeyboardCaptured;

    /// <summary>The viewport's camera is being turned: keys fly it.</summary>
    internal bool ViewportHasMouse => _shell != null && _ui.ViewportHasMouse;

    /// <summary>Camera movement read while the mouse was hidden, in pixels; tells a look from a click.</summary>
    internal void AddLook(float pixels) => _ui.AddLook(pixels);

    /// <summary>Shows a GPU texture as an image of the kit; see <see cref="ImGuiRenderer.CreateView"/>.</summary>
    internal UiImage CreateView(GpuTexture texture) => _renderer.CreateView(texture);

    internal void Show(UiImage image, GpuTexture texture) => _renderer.Show(image, texture);

    /// <summary>Uploads RGBA8 pixels as an image of the kit; see <see cref="ImGuiRenderer.CreateImage"/>.</summary>
    internal UiImage CreateImage(int width, int height, ReadOnlySpan<byte> rgba) => _renderer.CreateImage(width, height, rgba);

    /// <summary>Ends an image of <see cref="CreateView"/> or <see cref="CreateImage"/>.</summary>
    internal void Hide(UiImage image) => _renderer.DestroyImage(image);

    /// <summary>The 调参 panel is shown.</summary>
    public bool TuningOpen
    {
        get => _tuning.Open;
        set => _tuning.Open = value;
    }

    /// <summary>Unsaved edits in the 调参 panel.</summary>
    internal int TuningEdits => _tuning.EditCount;

    /// <summary>Why the 调参 panel may not write its files now (the game runs in the editor), or null.</summary>
    internal string? TuningLocked
    {
        set => _tuning.LockedReason = value;
    }

    internal void SaveTuning() => _tuning.SaveAll();

    /// <summary>The params files of the 调参 panel as they are now, for comparing before and after a play session.</summary>
    internal IReadOnlyList<TuningSource> TuningSources => _tuning.Sources;

    /// <summary>True while the feedback panel is open; the host pauses the simulation and the camera meanwhile.</summary>
    public bool FeedbackOpen => _feedback.IsOpen;

    /// <summary>True once after the 记录反馈 button was clicked: the host saves an entry and calls <see cref="OpenFeedback"/>.</summary>
    public bool TakeFeedbackRequest()
    {
        var requested = _feedbackRequested;
        _feedbackRequested = false;
        return requested;
    }

#if DEBUG
    /// <summary>Shows the hot reload icon (toolbar, left), toast (bottom right) and record panel for <paramref name="journal"/>. <paramref name="restartTooltip"/> explains what 重启并回放 restores.</summary>
    public void SetHotReload(HotReloadJournal journal, string restartTooltip)
    {
        _journal = journal;
        _hotReload = new HotReloadPanel(journal, restartTooltip);
    }

    /// <summary>True once after 重启并回放 was clicked.</summary>
    public bool TakeRestartRequest() => _hotReload != null && _hotReload.TakeRestartRequest();

    /// <summary>Opens 帮助 &gt; 组件样张, e.g. at start for <c>tools/ui-gallery.ps1</c>.</summary>
    public void OpenGallery() => _gallery.Open = true;
#endif

    /// <summary>Takes colors and sizes from this theme file from now on, and again whenever it changes. Without it the built-in copy is used.</summary>
    public void WatchTheme(string path) => _themeWatcher = new ThemeWatcher(path);

    /// <summary>UI scale in place of the display's (1.5 = 150 %), for checking layouts; null = follow the display again.</summary>
    public void OverrideScale(float? scale) => _scaleOverride = scale;

    /// <summary>Managed bytes allocated by the last <see cref="Update"/> and the drawing before it; 0 while nothing changes.</summary>
    public long LastFrameAllocation { get; private set; }

    /// <summary>
    /// Opens the feedback panel for an entry that was just saved. Keyboard and mouse go to the panel from now on.
    /// </summary>
    /// <param name="saveNote">Called on Enter with the typed note; returns null, or an error text to show in the panel.</param>
    public void OpenFeedback(FeedbackPanelData data, Func<string, string?> saveNote)
    {
        ImGui.SetCurrentContext(_context);
        _feedback.Open(_ui, data, saveNote);
        _window.KeyboardCaptured = true;
        _window.MouseCaptured = true;
    }

    /// <summary>
    /// While set, every rendered frame is copied into it with the UI on it (UI verification; F12, F9 and --frames
    /// captures stay without UI). The caller reads it back after <c>renderer.Render</c>.
    /// </summary>
    public Readback? Capture
    {
        get => _renderer.Capture;
        set => _renderer.Capture = value;
    }

    /// <summary>
    /// Window position of a named UI part as drawn in the last frame, for UI automation: <c>toolbar.feedback</c>,
    /// <c>toolbar.tuning</c>, <c>toolbar.weather</c>, <c>toolbar.help</c>, <c>feedback.note</c>, <c>feedback.screenshot</c>,
    /// <c>feedback.dirty</c>, <c>hotreload.icon</c>, <c>hotreload.restart</c>, <c>hotreload.toast</c>,
    /// <c>tuning.group.&lt;group&gt;</c>, <c>tuning.key.&lt;key&gt;</c> and others named with <see cref="Ui.Anchor"/>.
    /// </summary>
    public bool TryGetAnchor(string name, out Vector2 position)
    {
        position = default;
        return (_visible || _feedback.IsOpen) && _ui.TryGetAnchor(name, out position);
    }

    /// <summary>Sends a right click or the wheel to the UI at a position, for UI automation (the window only fakes the left button).</summary>
    public void PushMouse(Vector2 position, bool rightDown, float wheel)
    {
        ImGui.SetCurrentContext(_context);
        var io = ImGui.GetIO();
        io.AddMousePosEvent(position.X, position.Y);
        io.AddMouseButtonEvent((int)ImGuiMouseButton.Right, rightDown);
        if (wheel != 0f)
            io.AddMouseWheelEvent(0f, wheel);
    }

    /// <summary>Draws the UI built by the last <see cref="Update"/>; assign to <c>Renderer.Overlay</c>.</summary>
    public IFrameOverlay Overlay => _renderer;

    /// <summary>Lists a parameter file in the tuning panel; <paramref name="apply"/> must be the file's hot reload apply.</summary>
    public void AddParams(string path, ParamWatcher? watcher, Action<ParamFile> apply) => _tuning.Add(new TuningSource(path, apply, watcher));

    /// <summary>Edits <paramref name="key"/> in the first loaded params file that has it, like a tuning panel edit (applied now, saved with the panel); false when none has it.</summary>
    public bool EditParam(string key, string value) => _tuning.Edit(key, value);

    /// <summary>Builds this frame's UI (input events were fed during <see cref="Window.PumpEvents"/>).</summary>
    public void Update(double deltaSeconds)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        ImGui.SetCurrentContext(_context);
        _tuning.Poll();
        _feedback.ReleaseClosedImages();
        PollTheme(deltaSeconds);
        if (!_visible && !_feedback.IsOpen)
        {
            _window.KeyboardCaptured = false;
            _window.MouseCaptured = false;
            LastFrameAllocation = GC.GetAllocatedBytesForCurrentThread() - before;
            return;
        }
        var scale = _scaleOverride ?? ImGuiPlatform.ContentScale(_window.Handle);
        if (scale != _ui.Scale)
            _ui.Restyle(_ui.Theme, scale);
        _platform.NewFrame(deltaSeconds);
        _ui.BeginFrame(deltaSeconds);
        ImGui.NewFrame();
        var io = ImGui.GetIO();
        if (_visible)
            DrawTools();
        _feedback.Draw(_ui);
        ImGui.Render();
        _renderer.Submit(ImGui.GetDrawData());
        _platform.UpdateCursor();
        _window.KeyboardCaptured = io.WantCaptureKeyboard || io.WantTextInput || _ui.PopupOpen || _feedback.IsOpen;
        _window.MouseCaptured = io.WantCaptureMouse || _feedback.IsOpen;
        if (_shell != null && !_feedback.IsOpen)
        {
            // The picture is a widget too, but mouse and keys on it belong to the camera and the game.
            _window.KeyboardCaptured = io.WantTextInput || _ui.PopupOpen || !(_ui.ViewportHasKeys || _ui.ViewportHasMouse);
            _window.MouseCaptured = _ui.PopupOpen || !_ui.ViewportHasMouse;
        }
        if (!_visible && !_feedback.IsOpen)
            _platform.StopTextInput(); // the panel closed while the rest is hidden: no further frame would tell the IME
        LastFrameAllocation = GC.GetAllocatedBytesForCurrentThread() - before + _renderer.EncodeAllocation;
    }

    private void PollTheme(double deltaSeconds)
    {
        if (_themeWatcher == null || !_themeWatcher.Poll(deltaSeconds, out var theme))
            return;
        if (theme != null)
            _ui.Restyle(theme, _ui.Scale);
        else
            _log.WriteLine($"tools: theme not applied, keeping the previous one: {_themeWatcher.Path}: {_themeWatcher.Error}");
#if DEBUG
        RecordTheme(_themeWatcher);
#endif
    }

#if DEBUG
    /// <summary>The first load is not a change; everything later (and every error) goes to the hot reload record.</summary>
    private void RecordTheme(ThemeWatcher watcher)
    {
        var first = !_gallery.ThemeLoaded;
        _gallery.ThemeLoaded = true;
        _gallery.ThemePath = watcher.Path;
        _gallery.ThemeError = watcher.Error;
        if (_journal == null || (first && watcher.Error.Length == 0))
            return;
        var outcome = watcher.Error.Length == 0 ? HotReloadOutcome.Applied : HotReloadOutcome.Failed;
        var summary = watcher.Error.Length == 0 ? "界面主题已应用" : watcher.Error;
        _journal.Add(new HotReloadRecord(HotReloadLayer.Data, outcome, "主题", _journal.Relative(watcher.Path), summary) { FullPath = watcher.Path });
    }
#endif

    private void DrawTools()
    {
        // The editor has its own Ctrl+S, which saves both.
        if (_shell == null && _ui.SavePressed && _tuning.EditCount > 0)
            _tuning.SaveAll();
        if (_shell != null)
            _shell.Draw(_ui);
        else
            DrawToolbar();
        _tuning.Draw(_ui);
        var beside = _tuning.Open ? TuningPanel.Width + _ui.Theme.SpaceSm : 0f;
        var top = _shell == null ? 0f : BelowToolbar;
        Weather.Draw(_ui, beside, top);
        Atmosphere.Draw(_ui, beside + (Weather.IsShown ? WeatherPanel.Width + _ui.Theme.SpaceSm : 0f), top);
        Stream.Draw(_ui, _tuning.Open ? TuningPanel.Width + _ui.Theme.SpaceSm : 0f);
        Nav.Draw(_ui, _tuning.Open ? TuningPanel.Width + _ui.Theme.SpaceSm : 0f);
#if DEBUG
        _gallery.Draw(_ui);
        _hotReload?.DrawOverlays(_ui);
#endif
    }

    private void DrawToolbar()
    {
        using var toolbar = _ui.Toolbar("##toolbar");
        if (!toolbar.Visible)
            return;
        DrawToolbarItems();
        _ui.SameRow();
        _ui.AlignToFields();
        _ui.Muted("F1 隐藏");
    }

    /// <summary>The buttons of the tools that are not part of the editor: hot reload, 调参, 天气, 记录反馈, 帮助.</summary>
    internal void DrawToolbarItems()
    {
#if DEBUG
        if (_hotReload != null)
        {
            _hotReload.DrawToolbarIcon(_ui);
            _ui.SameRow();
        }
#endif
        using (_ui.Disabled(!_tuning.HasSources))
        {
            if (_ui.Button("调参", UiButtonKind.Quiet, UiIcon.Tuning, _tuning.HasSources ? "打开或关闭调参面板" : "当前没有加载 .params 文件", _tuning.Open))
                _tuning.Open = !_tuning.Open;
        }
        _ui.Anchor("toolbar.tuning");
        var edits = _tuning.EditCount;
        if (edits > 0)
        {
            _ui.SameRow();
            _ui.AlignToFields();
            _ui.Text($"{edits} 未保存", UiTone.Warning);
        }
        Weather.DrawToolbarButton(_ui);
        Atmosphere.DrawToolbarButton(_ui);
        Stream.DrawToolbarButton(_ui);
        Nav.DrawToolbarButton(_ui);
        if (FeedbackEnabled)
            DrawFeedbackButton();
#if DEBUG
        DrawHelpMenu();
#endif
    }

    private void DrawFeedbackButton()
    {
        _ui.SameRow();
        if (_ui.Button("记录反馈", UiButtonKind.Quiet, UiIcon.Feedback, "存下最近 5 秒的回放、截图和位置，再写一句备注（F9）"))
            _feedbackRequested = true;
        _ui.Anchor("toolbar.feedback");
    }

#if DEBUG
    private void DrawHelpMenu()
    {
        _ui.SameRow();
        using var menu = _ui.Menu("帮助", UiIcon.Help);
        if (!menu.Visible)
        {
            _ui.Anchor("toolbar.help");
            return;
        }
        if (_ui.MenuItem("组件样张", _gallery.Open))
            _gallery.Open = !_gallery.Open;
        _ui.Anchor("help.gallery");
    }
#endif

    private void OnEvent(in SDL_Event e)
    {
        // F1 belongs to the feedback panel's text field while that modal is open.
        if ((SDL_EventType)e.type == SDL_EventType.SDL_EVENT_KEY_DOWN && e.key.scancode == SDL_Scancode.SDL_SCANCODE_F1 && !e.key.repeat && !_feedback.IsOpen && _shell == null)
        {
            ToggleVisible();
            return;
        }
        if (!_visible && !_feedback.IsOpen)
            return;
        ImGui.SetCurrentContext(_context);
        _platform.HandleEvent(e);
    }

    private void ToggleVisible()
    {
        _visible = !_visible;
        ImGui.SetCurrentContext(_context);
        var io = ImGui.GetIO();
        io.ClearInputKeys();
        io.ClearInputMouse();
        if (!_visible)
            _platform.StopTextInput();
        else if (io.WantTextInput)
            _platform.StartTextInput(); // a text field stayed active while hidden; ImGui does not report the IME again
    }

    public void Dispose()
    {
        if (_context.Handle == null)
            return;
        _window.EventObserver = null;
        _window.KeyboardCaptured = false;
        _window.MouseCaptured = false;
        ImGui.SetCurrentContext(_context);
        _feedback.Close();
        _feedback.ReleaseClosedImages();
        _renderer.DestroyContextTextures();
        _renderer.Dispose();
        _platform.Dispose();
        ImGui.DestroyContext(_context);
#if DEBUG
        _ui.ForgetHandles();
#endif
        _context = default;
    }
}
