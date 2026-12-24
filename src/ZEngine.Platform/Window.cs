using System.Numerics;
using System.Runtime.InteropServices;
using SDL;
using static SDL.SDL3;

namespace ZEngine.Platform;

/// <summary>Sees an SDL event before <see cref="Window"/> handles it (tool UI input).</summary>
public delegate void WindowEventObserver(in SDL_Event e);

/// <summary>SDL3 window without a GPU API flag; exposes the Win32 handles for a WebGPU surface.</summary>
public sealed unsafe class Window : IDisposable
{
    /// <summary>Marks events made by the Push methods; SDL leaves the field at 0 and passes it on.</summary>
    private const uint PushedMark = 0x5A50;

    private readonly List<nint> _pushedText = [];
    private Gamepads? _gamepads;
    private SDL_Window* _window;
    private readonly bool _hidden;
    private bool _relativeMouse;
    private bool _fullscreen;

    /// <param name="hidden">For tests: the window never appears and gets only queued input (<see cref="PushKey"/> and the like) and virtual gamepads.</param>
    public Window(string title, int width, int height, bool hidden = false)
    {
        _hidden = hidden;
        if (hidden)
            UseVirtualGamepadsOnly();
        if (!SDL_Init(SDL_InitFlags.SDL_INIT_VIDEO | SDL_InitFlags.SDL_INIT_EVENTS))
            throw new InvalidOperationException($"SDL_Init failed: {SDL_GetError()}");
        _window = SDL_CreateWindow(title, width, height, SDL_WindowFlags.SDL_WINDOW_RESIZABLE | (hidden ? SDL_WindowFlags.SDL_WINDOW_HIDDEN : 0));
        if (_window == null)
        {
            var error = SDL_GetError();
            SDL_Quit();
            throw new InvalidOperationException($"SDL_CreateWindow failed: {error}");
        }
        var properties = SDL_GetWindowProperties(_window);
        Hwnd = SDL_GetPointerProperty(properties, SDL_PROP_WINDOW_WIN32_HWND_POINTER, IntPtr.Zero);
        HInstance = SDL_GetPointerProperty(properties, SDL_PROP_WINDOW_WIN32_INSTANCE_POINTER, IntPtr.Zero);
        if (Hwnd == IntPtr.Zero)
            throw new InvalidOperationException("window has no Win32 HWND (only Windows is supported)");
        Input.Width = width;
        Input.Height = height;
        UpdatePixelSize();
    }

    // A hidden window never has the focus, and a real gamepad on the desk must not steer a test.
    private static void UseVirtualGamepadsOnly()
    {
        SDL_SetHint(SDL_HINT_JOYSTICK_ALLOW_BACKGROUND_EVENTS, "1"u8);
        SDL_SetHint(SDL_HINT_JOYSTICK_HIDAPI, "0"u8);
        SDL_SetHint(SDL_HINT_JOYSTICK_RAWINPUT, "0"u8);
        SDL_SetHint(SDL_HINT_JOYSTICK_DIRECTINPUT, "0"u8);
        SDL_SetHint(SDL_HINT_JOYSTICK_WGI, "0"u8);
        SDL_SetHint(SDL_HINT_JOYSTICK_GAMEINPUT, "0"u8);
        SDL_SetHint(SDL_HINT_XINPUT_ENABLED, "0"u8);
    }

    public nint Hwnd { get; }

    public nint HInstance { get; }

    public Input Input { get; } = new();

    /// <summary>The SDL window, for the tool UI layer (text input, cursors, sizes).</summary>
    public SDL_Window* Handle => _window;

    /// <summary>Called for every event before the window handles it.</summary>
    public WindowEventObserver? EventObserver { get; set; }

    /// <summary>Set by the tool UI while it uses the keyboard: keys then do not reach <see cref="Input"/>.</summary>
    public bool KeyboardCaptured { get; set; }

    /// <summary>Set by the tool UI while the mouse is over it: clicks, wheel and motion then do not reach <see cref="Input"/>.</summary>
    public bool MouseCaptured { get; set; }

    /// <summary>
    /// Keyboard, mouse, focus and gamepads of the person at the computer are ignored; only the Push methods and virtual
    /// gamepads count. For UI automation, whose result must not depend on who touches the mouse meanwhile.
    /// </summary>
    public bool OnlyPushedInput { get; set; }

    /// <summary>
    /// Starts gamepad input (<see cref="Input.Gamepad"/>, with hot plugging); <paramref name="log"/> gets connect and
    /// disconnect messages. Separate from opening the window because SDL's start-up of it blocks for about a second.
    /// </summary>
    public void OpenGamepads(TextWriter? log = null) => _gamepads ??= new Gamepads(log);

    /// <summary>
    /// Processes pending SDL events and refreshes <see cref="Input"/> for this frame. Waits up to <paramref name="waitMs"/>
    /// for the first event so a loop that cannot present does not spin.
    /// </summary>
    public void PumpEvents(int waitMs = 0)
    {
        Input.BeginFrame();
        SDL_Event e;
        if (waitMs > 0 && SDL_WaitEventTimeout(&e, waitMs))
            HandleEvent(e);
        while (SDL_PollEvent(&e))
            HandleEvent(e);
        // Read from the window, not tracked from events: a missed restore event would leave the loop idle forever.
        Input.Minimized = (SDL_GetWindowFlags(_window) & SDL_WindowFlags.SDL_WINDOW_MINIMIZED) != 0;
        var keys = SDL_GetKeyboardState(null);
        for (var scancode = (SDL_Scancode)0; scancode < SDL_Scancode.SDL_SCANCODE_COUNT; scancode++)
            Input.SetDown(scancode, !KeyboardCaptured && !OnlyPushedInput && keys[(int)scancode]);
        if (_gamepads == null)
            return;
        // SDL keeps the last stick position of a window that lost focus; read it as released instead.
        _gamepads.Poll(SDL_GetKeyboardFocus() == _window || SDL_GetHintBoolean(SDL_HINT_JOYSTICK_ALLOW_BACKGROUND_EVENTS, false));
        Input.Gamepad = _gamepads.Active;
    }

    /// <summary>Pixels per point the display asks for: 1.5 at 150 %.</summary>
    public float DisplayScale
    {
        get
        {
            var scale = SDL_GetWindowDisplayScale(_window);
            return scale > 0f ? scale : 1f;
        }
    }

    /// <summary>The whole screen without changing its resolution; the new size arrives with the next events (<see cref="Input.Resized"/>). A hidden window only remembers it.</summary>
    public bool Fullscreen
    {
        get => _hidden ? _fullscreen : (SDL_GetWindowFlags(_window) & SDL_WindowFlags.SDL_WINDOW_FULLSCREEN) != 0;
        set
        {
            _fullscreen = value;
            if (!_hidden)
                SDL_SetWindowFullscreen(_window, value);
        }
    }

    /// <summary>Shows or hides the pointer over the window.</summary>
    public void ShowPointer(bool visible)
    {
        if (visible)
            SDL_ShowCursor();
        else
            SDL_HideCursor();
    }

    public void SetTitle(string title) => SDL_SetWindowTitle(_window, title);

    /// <summary>Minimizes the window; <see cref="Input.Minimized"/> follows on the next <see cref="PumpEvents"/>.</summary>
    public void Minimize() => SDL_MinimizeWindow(_window);

    /// <summary>
    /// Queues a key press or release as if it came from the keyboard (UI automation; handled by the next
    /// <see cref="PumpEvents"/>). <paramref name="name"/> is an SDL scancode name such as <c>F9</c>, <c>Return</c> or
    /// <c>Escape</c>, with the modifiers held before it, e.g. <c>Ctrl+Shift+Z</c>; returns false when SDL does not know it. Held-key state (<see cref="Input.IsDown"/>) is not affected.
    /// </summary>
    public bool PushKey(string name, bool down)
    {
        var keys = name.Split('+');
        var scancode = SDL_GetScancodeFromName(keys[^1]);
        if (scancode == SDL_Scancode.SDL_SCANCODE_UNKNOWN)
            return false;
        SDL_Event e = default;
        // Letting go of the key lets go of the modifiers too.
        foreach (var modifier in keys.AsSpan(0, down ? keys.Length - 1 : 0))
        {
            e.key.mod |= modifier switch
            {
                "Ctrl" => SDL_Keymod.SDL_KMOD_LCTRL,
                "Shift" => SDL_Keymod.SDL_KMOD_LSHIFT,
                "Alt" => SDL_Keymod.SDL_KMOD_LALT,
                _ => SDL_Keymod.SDL_KMOD_NONE,
            };
        }
        e.key.type = down ? SDL_EventType.SDL_EVENT_KEY_DOWN : SDL_EventType.SDL_EVENT_KEY_UP;
        e.key.windowID = SDL_GetWindowID(_window);
        e.key.scancode = scancode;
        e.key.key = SDL_GetKeyFromScancode(scancode, SDL_Keymod.SDL_KMOD_NONE, false);
        e.key.down = down;
        return Push(&e);
    }

    /// <summary>Queues committed text as if typed or sent by the input method (UI automation).</summary>
    public void PushText(string text)
    {
        // SDL keeps only the pointer; the buffer lives until the window is disposed.
        var buffer = Marshal.StringToCoTaskMemUTF8(text);
        _pushedText.Add(buffer);
        SDL_Event e = default;
        e.text.type = SDL_EventType.SDL_EVENT_TEXT_INPUT;
        e.text.windowID = SDL_GetWindowID(_window);
        e.text.text = (byte*)buffer;
        Push(&e);
    }

    /// <summary>Queues a mouse move to a window position (UI automation).</summary>
    public void PushMouseMove(float x, float y)
    {
        SDL_Event e = default;
        e.motion.type = SDL_EventType.SDL_EVENT_MOUSE_MOTION;
        e.motion.windowID = SDL_GetWindowID(_window);
        e.motion.x = x;
        e.motion.y = y;
        Push(&e);
    }

    /// <summary>Queues a left mouse button press or release at a window position (UI automation).</summary>
    public void PushMouseButton(float x, float y, bool down)
    {
        SDL_Event e = default;
        e.button.type = down ? SDL_EventType.SDL_EVENT_MOUSE_BUTTON_DOWN : SDL_EventType.SDL_EVENT_MOUSE_BUTTON_UP;
        e.button.windowID = SDL_GetWindowID(_window);
        e.button.button = (byte)SDL_BUTTON_LEFT;
        e.button.down = down;
        e.button.x = x;
        e.button.y = y;
        Push(&e);
    }

    private static bool Push(SDL_Event* e)
    {
        e->common.reserved = PushedMark;
        return SDL_PushEvent(e);
    }

    private static bool IsFromPerson(in SDL_Event e) => (SDL_EventType)e.type switch
    {
        SDL_EventType.SDL_EVENT_KEY_DOWN or SDL_EventType.SDL_EVENT_KEY_UP or SDL_EventType.SDL_EVENT_TEXT_INPUT => e.common.reserved != PushedMark,
        SDL_EventType.SDL_EVENT_MOUSE_MOTION or SDL_EventType.SDL_EVENT_MOUSE_WHEEL or SDL_EventType.SDL_EVENT_MOUSE_BUTTON_DOWN or SDL_EventType.SDL_EVENT_MOUSE_BUTTON_UP => e.common.reserved != PushedMark,
        // The pointer leaving or another window coming to the front would break off a drag.
        SDL_EventType.SDL_EVENT_WINDOW_MOUSE_LEAVE or SDL_EventType.SDL_EVENT_WINDOW_FOCUS_GAINED or SDL_EventType.SDL_EVENT_WINDOW_FOCUS_LOST => true,
        SDL_EventType.SDL_EVENT_GAMEPAD_ADDED => !SDL_IsJoystickVirtual(e.gdevice.which),
        _ => false,
    };

    private void HandleEvent(in SDL_Event e)
    {
        if (OnlyPushedInput && IsFromPerson(e))
            return;
        EventObserver?.Invoke(e);
        _gamepads?.HandleEvent(e);
        switch ((SDL_EventType)e.type)
        {
            case SDL_EventType.SDL_EVENT_QUIT:
            case SDL_EventType.SDL_EVENT_WINDOW_CLOSE_REQUESTED:
                Input.QuitRequested = true;
                break;
            case SDL_EventType.SDL_EVENT_WINDOW_PIXEL_SIZE_CHANGED:
                UpdatePixelSize();
                Input.Resized = true;
                break;
            case SDL_EventType.SDL_EVENT_KEY_DOWN:
                if (e.key.repeat || KeyboardCaptured)
                    break;
                Input.SetPressed(e.key.scancode);
                break;
            case SDL_EventType.SDL_EVENT_MOUSE_BUTTON_DOWN:
            case SDL_EventType.SDL_EVENT_MOUSE_BUTTON_UP:
                if (e.button.down && MouseCaptured)
                    break;
                MoveMouse(e.button.x, e.button.y);
                Input.SetMouseButton(e.button.button, e.button.down);
                if (e.button.button == SDL_BUTTON_RIGHT)
                    SetRelativeMouse(e.button.down);
                break;
            case SDL_EventType.SDL_EVENT_MOUSE_WHEEL:
                if (!MouseCaptured)
                    Input.MouseWheel += e.wheel.y;
                break;
            case SDL_EventType.SDL_EVENT_MOUSE_MOTION:
                if (!MouseCaptured)
                {
                    Input.MouseMotion += new Vector2(e.motion.xrel, e.motion.yrel);
                    MoveMouse(e.motion.x, e.motion.y);
                }
                if (!_relativeMouse)
                    break;
                Input.MouseDeltaX += e.motion.xrel;
                Input.MouseDeltaY += e.motion.yrel;
                break;
        }
    }

    private void MoveMouse(float x, float y)
    {
        var position = new Vector2(x, y) * SDL_GetWindowPixelDensity(_window);
        Input.MouseMoved |= position != Input.MousePosition;
        Input.MousePosition = position;
    }

    private void SetRelativeMouse(bool enabled)
    {
        if (_relativeMouse == enabled)
            return;
        _relativeMouse = enabled;
        SDL_SetWindowRelativeMouseMode(_window, enabled);
    }

    private void UpdatePixelSize()
    {
        int width;
        int height;
        if (!SDL_GetWindowSizeInPixels(_window, &width, &height))
            return;
        Input.Width = width;
        Input.Height = height;
    }

    public void Dispose()
    {
        if (_window == null)
            return;
        _gamepads?.Dispose();
        SDL_DestroyWindow(_window);
        _window = null;
        foreach (var buffer in _pushedText)
            Marshal.FreeCoTaskMem(buffer);
        _pushedText.Clear();
        SDL_Quit();
    }
}
