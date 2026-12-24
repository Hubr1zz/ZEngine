using System.Numerics;
using ZEngine.Render;
using ZEngine.Tools.Kit;
using ZEngine.UI;
using ZEngine.WebGPU;
using GameFonts = ZEngine.UI.UiFonts;

namespace ZEngine.Editor;

/// <summary>
/// Draws a screen for the 界面 panel with the same layout, fonts and pass the game uses, at the size of a chosen window. In
/// a trial (<see cref="Start"/>) the mouse uses the menu as a player does; its settings are thrown away afterwards.
/// </summary>
internal sealed unsafe class UiPreview : IDisposable
{
    private readonly GameFonts _fonts;
    private readonly UiImages _images;
    private readonly UiRenderer _renderer;
    private readonly EditorPicture _picture;
    private readonly EditorPicture.Painter _paint;
    private UiSystem _system;
    private (UiScreen? Screen, int Version, Vector2 Size, float Scale) _drawn;

    public UiPreview(EditorContext editor, Action<string> tell)
    {
        var folder = new UiFolder(Path.Combine(editor.Host.ContentFolder, "ui"), Path.GetRelativePath(editor.AssetRoot, Path.Combine(editor.Host.ContentFolder, "ui")).Replace('\\', '/'));
        Folder = folder;
        Settings = PlayerSettings.Create();
        Screens = new UiScreens(folder, UiFolder.Engine(editor.AssetRoot), Settings, (_, problem) =>
        {
            if (problem != null)
                tell(problem);
        });
        _fonts = new GameFonts(editor.AssetRoot, Console.Out);
        _images = new UiImages(editor.AssetRoot, Console.Out);
        _picture = editor.CreatePicture("editor.game_ui");
        _renderer = new UiRenderer(_picture.Gpu, _picture.Format, _fonts, _images);
        _system = new UiSystem(Screens, _fonts, _images.SizeOf);
        _paint = Paint;
    }

    /// <summary>Where the game's own screens are.</summary>
    public UiFolder Folder { get; }

    public UiScreens Screens { get; }

    /// <summary>The player settings of the preview; <see cref="PlayerSettings.UiScale"/> is its scale.</summary>
    public UiSettings Settings { get; }

    public UiImage Image => _picture.Image;

    /// <summary>Size of the pretended game window.</summary>
    public Vector2 Size { get; set; } = new(1280f, 720f);

    public bool IsTrying { get; private set; }

    /// <summary>The screen that is shown, with its rectangles in pixels of <see cref="Size"/>.</summary>
    public UiScreen? Shown => _system.Current;

    /// <summary>Lays the screen out and draws it when anything about it changed.</summary>
    public void Show(UiScreen screen)
    {
        var now = (screen, _system.Version, Size, Scale);
        if (now == _drawn)
            return;
        _system.Show(screen, (int)Size.X, (int)Size.Y, Scale);
        Render();
        _drawn = (screen, _system.Version, Size, Scale);
    }

    /// <summary>Begins a trial with the file as the game would load it.</summary>
    public void Start(string screen)
    {
        // A new one, because "quit" and the scroll positions of the last trial stay with a system.
        _system = new UiSystem(Screens, _fonts, _images.SizeOf);
        _drawn = default;
        IsTrying = _system.Open(screen);
    }

    public void Stop()
    {
        IsTrying = false;
        _drawn = default;
    }

    /// <summary>One frame of a trial. Returns what ended it, or null.</summary>
    public string? Try(in UiFrameInput input, float seconds)
    {
        _system.Update(input, (int)Size.X, (int)Size.Y, Scale, seconds);
        if (_drawn != (_system.Current, _system.Version, Size, Scale))
            Render();
        _drawn = (_system.Current, _system.Version, Size, Scale);
        if (_system.QuitRequested)
            return "试用结束：游戏里会在这里退出";
        return _system.IsOpen ? null : "试用结束：游戏里会在这里关闭菜单，回到游戏";
    }

    private float Scale => UiSystem.ScaleFor((int)Size.Y, 1f, float.Parse(Settings.Word(PlayerSettings.UiScale), System.Globalization.CultureInfo.InvariantCulture));

    private void Render() => _picture.Render((int)Size.X, (int)Size.Y, Screens.Style.Tokens.Colors["color.border"], _paint);

    private void Paint(WGPUCommandEncoderImpl* encoder, GpuTexture picture) => _renderer.Draw(encoder, picture.View, picture.Width, picture.Height, _system);

    public void Dispose()
    {
        _renderer.Dispose();
        _picture.Dispose();
        _fonts.Dispose();
    }
}
