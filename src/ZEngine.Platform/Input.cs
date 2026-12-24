using System.Numerics;
using SDL;

namespace ZEngine.Platform;

/// <summary>Keys the host reads directly (development shortcuts, fly camera). Values are SDL scancodes; player input goes through <see cref="InputMap"/>.</summary>
public enum Key
{
    W = SDL_Scancode.SDL_SCANCODE_W,
    A = SDL_Scancode.SDL_SCANCODE_A,
    S = SDL_Scancode.SDL_SCANCODE_S,
    D = SDL_Scancode.SDL_SCANCODE_D,
    Q = SDL_Scancode.SDL_SCANCODE_Q,
    E = SDL_Scancode.SDL_SCANCODE_E,
    C = SDL_Scancode.SDL_SCANCODE_C,
    LeftShift = SDL_Scancode.SDL_SCANCODE_LSHIFT,
    Escape = SDL_Scancode.SDL_SCANCODE_ESCAPE,
    F9 = SDL_Scancode.SDL_SCANCODE_F9,
    F12 = SDL_Scancode.SDL_SCANCODE_F12,
}

/// <summary>Per-frame snapshot of keyboard, mouse and the active gamepad, filled by <see cref="Window.PumpEvents"/>.</summary>
public sealed class Input
{
    private readonly bool[] _down = new bool[(int)SDL_Scancode.SDL_SCANCODE_COUNT];
    private readonly bool[] _pressed = new bool[(int)SDL_Scancode.SDL_SCANCODE_COUNT];
    private uint _mouseDown;
    private uint _mousePressed;

    public bool QuitRequested { get; internal set; }

    /// <summary>True once per request to close the window, for a host that may stay open after it.</summary>
    public bool TakeQuitRequest()
    {
        var requested = QuitRequested;
        QuitRequested = false;
        return requested;
    }

    /// <summary>True when the drawable size changed this frame; see <see cref="Width"/>/<see cref="Height"/>.</summary>
    public bool Resized { get; internal set; }

    /// <summary>True while the window is minimized (the window's own state, refreshed by <see cref="Window.PumpEvents"/>).</summary>
    public bool Minimized { get; internal set; }

    public int Width { get; internal set; }

    public int Height { get; internal set; }

    /// <summary>Relative mouse motion this frame, only accumulated while the right button is held.</summary>
    public float MouseDeltaX { get; internal set; }

    public float MouseDeltaY { get; internal set; }

    /// <summary>All mouse motion this frame in pixels (y down), except over the tool UI.</summary>
    public Vector2 MouseMotion { get; internal set; }

    /// <summary>Where the pointer is, in pixels of the window (y down).</summary>
    public Vector2 MousePosition { get; internal set; }

    /// <summary>The pointer moved this frame, and not over the tool UI.</summary>
    public bool MouseMoved { get; internal set; }

    /// <summary>The left button went down this frame, not over the tool UI.</summary>
    public bool LeftPressed => (_mousePressed & 2u) != 0;

    public bool LeftHeld => (_mouseDown & 2u) != 0;

    /// <summary>Wheel notches this frame, positive away from the user.</summary>
    public float MouseWheel { get; internal set; }

    /// <summary>The gamepad used last; neutral when none is connected or the window has no focus.</summary>
    public GamepadState Gamepad { get; internal set; } = GamepadState.Neutral;

    public bool IsDown(Key key) => _down[(int)key];

    /// <summary>True on the frame the key went down (no key repeat).</summary>
    public bool WasPressed(Key key) => _pressed[(int)key];

    /// <summary>Held, or pressed and released again within this frame, so a short tap is not lost.</summary>
    internal bool IsActive(SDL_Scancode scancode) => _down[(int)scancode] || _pressed[(int)scancode];

    /// <summary>Like <see cref="IsActive"/> for a mouse button (SDL number, 1 = left).</summary>
    internal bool IsMouseActive(int button) => ((_mouseDown | _mousePressed) & 1u << button) != 0;

    internal void BeginFrame()
    {
        Array.Clear(_pressed);
        _mousePressed = 0;
        Resized = false;
        MouseDeltaX = 0f;
        MouseDeltaY = 0f;
        MouseMotion = Vector2.Zero;
        MouseMoved = false;
        MouseWheel = 0f;
    }

    internal void SetDown(SDL_Scancode scancode, bool down) => _down[(int)scancode] = down;

    internal void SetPressed(SDL_Scancode scancode) => _pressed[(int)scancode] = true;

    internal void SetMouseButton(int button, bool down)
    {
        var bit = 1u << button;
        if (!down)
        {
            _mouseDown &= ~bit;
            return;
        }
        _mouseDown |= bit;
        _mousePressed |= bit;
    }
}
