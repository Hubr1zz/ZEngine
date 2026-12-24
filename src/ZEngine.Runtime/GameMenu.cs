using System.Collections.Immutable;
using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core;
using ZEngine.Platform;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.UI;
using ZEngine.WebGPU;

namespace ZEngine.Runtime;

/// <summary>The picture the game's menu is laid out in, in window pixels.</summary>
public readonly record struct MenuArea(Vector2 Origin, int Width, int Height);

/// <summary>
/// The game's menus in a window run that plays: <c>ui.menu</c> (Esc, start) opens the screen <c>pause</c>, and the player's
/// settings take effect as soon as they change. The host pauses the simulation while <see cref="IsOpen"/>, so a pause is not
/// in the replay. The settings file is read and written unless the run is automated (--frames or a UI script) without
/// --settings: such a run must not depend on this computer.
/// <para>
/// In the editor (<c>embedded</c>) the menu lies in the viewport's picture (<see cref="MenuArea"/>). It starts from the default
/// settings and saves none, leaves the window and the pointer alone, and gives the volumes back when the game stops.
/// </para>
/// </summary>
public sealed class GameMenu : IDisposable
{
    private const string FirstScreen = "pause";

    private static readonly ImmutableArray<(string Action, UiButtons Button)> _buttons = [(UiActions.Up, UiButtons.Up), (UiActions.Down, UiButtons.Down), (UiActions.Left, UiButtons.Left), (UiActions.Right, UiButtons.Right), (UiActions.Confirm, UiButtons.Confirm), (UiActions.Back, UiButtons.Back)];

    private readonly Window _window;
    private readonly ActionInput _actions;
    private readonly AudioSystem? _audio;
    private readonly GameUi _ui;
    private readonly UiSettings _settings = PlayerSettings.Create();
    private readonly SettingsFile? _file;
    private int _applied = -1;
    private bool _pointerShown = true;
    private float? _displayScale;
    private readonly bool _embedded;
    private Vector2 _origin;

    /// <param name="told">Told after an edited .ui or .style file was read again: its path and the error, or null.</param>
    /// <param name="embedded">The game runs inside the editor.</param>
    public GameMenu(Window window, GpuDevice gpu, WGPUTextureFormat format, IGame game, string? root, RunOptions options, bool automated, ActionInput actions, AudioSystem? audio, Action<string, string?> told, bool embedded = false)
    {
        _embedded = embedded;
        _window = window;
        _actions = actions;
        _audio = audio;
        if (!embedded && (options.Settings != null || !automated))
            _file = new SettingsFile(options.Settings ?? SettingsFile.DefaultPath(game.Name), _settings, Console.Out);
        // With --content the game shows what the editor wrote there.
        var folder = options.Content == null ? null : new UiFolder(Path.Combine(options.Content, "ui"), "ui");
        _ui = new GameUi(gpu, format, game, root, _settings, folder, told);
        if (_file is { Problem.Length: > 0 })
            _ui.System.Notify(_file.Problem);
        Apply();
    }

    public IFrameUi Renderer => _ui.Renderer;

    public bool IsOpen => _ui.System.IsOpen;

    /// <summary>The player chose to leave the game.</summary>
    public bool QuitRequested => _ui.System.QuitRequested;

    /// <summary>The same for a host that goes on running: true once, and the menu is closed.</summary>
    public bool TakeQuitRequest()
    {
        if (!_ui.System.TakeQuitRequest())
            return false;
        _ui.System.CloseAll();
        return true;
    }

    /// <summary>Name of the screen on top, or null.</summary>
    public string? Screen => _ui.System.Current?.Name;

    /// <summary>The player's mouse sensitivity, negative where inverted.</summary>
    public Vector2 MouseGain => _actions.MouseGain;

    /// <summary>Managed bytes the last frame allocated for the UI.</summary>
    public long LastFrameAllocation { get; private set; }

    /// <summary>Once per frame, after the actions were sampled.</summary>
    /// <param name="blocked">Something else has the keyboard (the feedback panel): the menu stays as it is.</param>
    /// <param name="area">Where the game's picture is; null for the whole window.</param>
    public void Update(Input input, double seconds, bool blocked, MenuArea? area = null)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var system = _ui.System;
        _origin = area?.Origin ?? Vector2.Zero;
        var width = area?.Width ?? input.Width;
        var height = area?.Height ?? input.Height;
        var mouse = input.MousePosition - _origin;
        var frame = new UiFrameInput(UiButtons.None, UiButtons.None, mouse, false, false, false, 0f);
        if (!blocked && system.IsOpen)
            frame = Sample(input, mouse);
        // Esc is back and menu at once: back wins, so that it closes one screen and not all of them.
        if (!blocked && _actions.WasPressed(UiActions.Menu) && (frame.Pressed & UiButtons.Back) == 0)
            Toggle();
        var scale = UiSystem.ScaleFor(height, _displayScale ?? _window.DisplayScale, float.Parse(_settings.Word(PlayerSettings.UiScale), System.Globalization.CultureInfo.InvariantCulture));
        system.Update(frame, width, height, scale, (float)Math.Min(seconds, 0.1));
        if (_settings.Version != _applied)
            Apply();
        _file?.Update(seconds);
        ShowPointer(!system.IsOpen || system.UsesMouse);
        // Drawing happened in the frame before.
        LastFrameAllocation = GC.GetAllocatedBytesForCurrentThread() - before + _ui.Renderer.LastAllocation;
    }

    /// <summary>Middle of a control of the open screen in window pixels, for UI automation.</summary>
    public bool TryGetAnchor(string control, out Vector2 position)
    {
        position = _ui.System.Current?.Find(control)?.Rect.Center ?? default;
        if (position == default)
            return false;
        position += _origin;
        return true;
    }

    /// <summary>Pixels per point in place of the display's, for UI automation.</summary>
    public void OverrideScale(float scale) => _displayScale = scale;

    private void Toggle()
    {
        if (_ui.System.IsOpen)
            _ui.System.CloseAll();
        else
            _ui.System.Open(FirstScreen);
    }

    private UiFrameInput Sample(Input input, Vector2 mouse)
    {
        var pressed = UiButtons.None;
        var held = UiButtons.None;
        foreach (var (action, button) in _buttons)
        {
            if (_actions.WasPressed(action))
                pressed |= button;
            if (_actions.IsDown(action))
                held |= button;
        }
        return new UiFrameInput(pressed, held, mouse, input.MouseMoved, input.LeftPressed, input.LeftHeld, input.MouseWheel);
    }

    private void Apply()
    {
        _applied = _settings.Version;
        _audio?.SetPlayerVolumes(new BusVolumes(_settings.Get(PlayerSettings.MasterVolume), _settings.Get(PlayerSettings.MusicVolume), _settings.Get(PlayerSettings.AmbientVolume), _settings.Get(PlayerSettings.EffectsVolume), _settings.Get(PlayerSettings.InterfaceVolume)));
        _actions.MouseGain = Gain(PlayerSettings.MouseSensitivity, PlayerSettings.MouseInvertY);
        _actions.StickGain = Gain(PlayerSettings.StickSensitivity, PlayerSettings.StickInvertY);
        var fullscreen = _settings.Word(PlayerSettings.WindowMode) == PlayerSettings.Fullscreen;
        if (!_embedded && fullscreen != _window.Fullscreen)
            _window.Fullscreen = fullscreen;
    }

    private Vector2 Gain(string sensitivity, string invert)
    {
        var gain = _settings.Get(sensitivity);
        return new Vector2(gain, _settings.IsOn(invert) ? -gain : gain);
    }

    private void ShowPointer(bool shown)
    {
        if (shown == _pointerShown || _embedded)
            return;
        _pointerShown = shown;
        _window.ShowPointer(shown);
    }

    public void Dispose()
    {
        _file?.Flush();
        if (_embedded)
            _audio?.SetPlayerVolumes(BusVolumes.Full);
        ShowPointer(true);
        _ui.Dispose();
    }
}
