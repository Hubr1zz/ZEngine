using SDL;
using static SDL.SDL3;

namespace ZEngine.Platform;

/// <summary>
/// Connected gamepads through SDL3's Gamepad interface: opened and closed as they are plugged in and out, at any time.
/// With several, <see cref="Active"/> is the one whose button or stick was pushed last; a stick drifting below
/// <see cref="TakeOverThreshold"/> or a control that was already held does not take over.
/// </summary>
public sealed unsafe class Gamepads : IDisposable
{
    /// <summary>How far a stick or trigger of another gamepad must be pushed to make that gamepad the active one.</summary>
    public const float TakeOverThreshold = 0.5f;

    private readonly List<Pad> _pads = [];
    private readonly TextWriter? _log;
    private readonly bool _initialized;
    private Pad? _active;
    private long _uses;

    private sealed class Pad(SDL_JoystickID id, SDL_Gamepad* handle, string name)
    {
        public readonly SDL_JoystickID Id = id;
        public readonly SDL_Gamepad* Handle = handle;
        public readonly string Name = name;
        public readonly GamepadState State = new();
        public uint Pressed;
        public ulong Engaged;
        public long LastUse;
    }

    /// <summary>Starts SDL's gamepad support. A failure is logged and leaves keyboard and mouse working. Pads already connected arrive as events.</summary>
    public Gamepads(TextWriter? log = null)
    {
        _log = log;
        _initialized = SDL_InitSubSystem(SDL_InitFlags.SDL_INIT_GAMEPAD);
        if (!_initialized)
            _log?.WriteLine($"gamepad: not available: {SDL_GetError()}");
    }

    public int Count => _pads.Count;

    /// <summary>Name of the gamepad used last, or null when none is connected.</summary>
    public string? ActiveName => _active?.Name;

    /// <summary>State of the gamepad used last; neutral when none is connected.</summary>
    public GamepadState Active => _active?.State ?? GamepadState.Neutral;

    /// <summary>Handles plugging in and out, and button presses (so a tap shorter than a frame is not lost); ignores other events.</summary>
    public void HandleEvent(in SDL_Event e)
    {
        switch ((SDL_EventType)e.type)
        {
            case SDL_EventType.SDL_EVENT_GAMEPAD_ADDED:
                Add(e.gdevice.which);
                break;
            case SDL_EventType.SDL_EVENT_GAMEPAD_REMOVED:
                Remove(e.gdevice.which);
                break;
            case SDL_EventType.SDL_EVENT_GAMEPAD_BUTTON_DOWN:
                var index = IndexOf(e.gbutton.which);
                if (index >= 0)
                    _pads[index].Pressed |= 1u << e.gbutton.button;
                break;
        }
    }

    /// <summary>Reads every gamepad and picks the active one; call after the frame's events. Without <paramref name="focused"/> all read neutral.</summary>
    public void Poll(bool focused)
    {
        foreach (var pad in _pads)
        {
            Read(pad, focused);
            var engaged = pad.State.Engaged(TakeOverThreshold);
            if ((engaged & ~pad.Engaged) != 0)
            {
                pad.LastUse = ++_uses;
                _active = pad;
            }
            pad.Engaged = engaged;
        }
    }

    private static void Read(Pad pad, bool focused)
    {
        var pressed = pad.Pressed;
        pad.Pressed = 0;
        if (!focused)
        {
            pad.State.Clear();
            return;
        }
        for (var button = (SDL_GamepadButton)0; button < SDL_GamepadButton.SDL_GAMEPAD_BUTTON_COUNT; button++)
            pad.State.SetButton(button, SDL_GetGamepadButton(pad.Handle, button) || (pressed & 1u << (int)button) != 0);
        for (var axis = (SDL_GamepadAxis)0; axis < SDL_GamepadAxis.SDL_GAMEPAD_AXIS_COUNT; axis++)
            pad.State.SetAxis(axis, SDL_GetGamepadAxis(pad.Handle, axis) / (float)short.MaxValue);
    }

    private void Add(SDL_JoystickID id)
    {
        if (IndexOf(id) >= 0)
            return;
        var handle = SDL_OpenGamepad(id);
        if (handle == null)
        {
            _log?.WriteLine($"gamepad: cannot open a connected gamepad: {SDL_GetError()}");
            return;
        }
        var pad = new Pad(id, handle, SDL_GetGamepadName(handle) ?? "unknown");
        _pads.Add(pad);
        _active ??= pad;
        _log?.WriteLine($"gamepad: connected '{pad.Name}' ({_pads.Count} connected)");
    }

    private void Remove(SDL_JoystickID id)
    {
        var index = IndexOf(id);
        if (index < 0)
            return;
        var pad = _pads[index];
        _pads.RemoveAt(index);
        SDL_CloseGamepad(pad.Handle);
        if (_active == pad)
            _active = _pads.MaxBy(other => other.LastUse);
        _log?.WriteLine($"gamepad: disconnected '{pad.Name}' ({_pads.Count} connected)");
    }

    private int IndexOf(SDL_JoystickID id)
    {
        for (var i = 0; i < _pads.Count; i++)
        {
            if (_pads[i].Id == id)
                return i;
        }
        return -1;
    }

    public void Dispose()
    {
        foreach (var pad in _pads)
            SDL_CloseGamepad(pad.Handle);
        _pads.Clear();
        _active = null;
        if (_initialized)
            SDL_QuitSubSystem(SDL_InitFlags.SDL_INIT_GAMEPAD);
    }
}
