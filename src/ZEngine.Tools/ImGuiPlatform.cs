using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Hexa.NET.ImGui;
using SDL;
using static SDL.SDL3;

namespace ZEngine.Tools;

/// <summary>
/// SDL3 to Dear ImGui glue in C# (no native backend, so only the SDL3.dll of ppy.SDL3-CS is loaded): mouse, wheel,
/// keyboard with modifiers, UTF-8 text input, window focus, cursor shapes, display size and framebuffer scale. The
/// IME (e.g. Microsoft Pinyin) is drawn by the OS; ImGui reports the caret through <c>PlatformSetImeDataFn</c> and
/// text input is started only while an ImGui text field is active, so game keys never reach the IME otherwise.
/// </summary>
internal sealed unsafe class ImGuiPlatform : IDisposable
{
    private readonly SDL_Window* _window;
    private readonly nint[] _cursors = new nint[(int)ImGuiMouseCursor.Count];
    private ImGuiMouseCursor _lastCursor = ImGuiMouseCursor.Count;

    public ImGuiPlatform(SDL_Window* window)
    {
        _window = window;
        var io = ImGui.GetIO();
        io.BackendFlags |= ImGuiBackendFlags.HasMouseCursors;
        var platform = ImGui.GetPlatformIO();
        platform.PlatformImeUserData = window;
        platform.PlatformSetImeDataFn = (delegate* unmanaged[Cdecl]<ImGuiContext*, ImGuiViewport*, ImGuiPlatformImeData*, void>)&SetImeData;
        _cursors[(int)ImGuiMouseCursor.Arrow] = (nint)SDL_CreateSystemCursor(SDL_SystemCursor.SDL_SYSTEM_CURSOR_DEFAULT);
        _cursors[(int)ImGuiMouseCursor.TextInput] = (nint)SDL_CreateSystemCursor(SDL_SystemCursor.SDL_SYSTEM_CURSOR_TEXT);
        _cursors[(int)ImGuiMouseCursor.ResizeAll] = (nint)SDL_CreateSystemCursor(SDL_SystemCursor.SDL_SYSTEM_CURSOR_MOVE);
        _cursors[(int)ImGuiMouseCursor.ResizeNs] = (nint)SDL_CreateSystemCursor(SDL_SystemCursor.SDL_SYSTEM_CURSOR_NS_RESIZE);
        _cursors[(int)ImGuiMouseCursor.ResizeEw] = (nint)SDL_CreateSystemCursor(SDL_SystemCursor.SDL_SYSTEM_CURSOR_EW_RESIZE);
        _cursors[(int)ImGuiMouseCursor.ResizeNesw] = (nint)SDL_CreateSystemCursor(SDL_SystemCursor.SDL_SYSTEM_CURSOR_NESW_RESIZE);
        _cursors[(int)ImGuiMouseCursor.ResizeNwse] = (nint)SDL_CreateSystemCursor(SDL_SystemCursor.SDL_SYSTEM_CURSOR_NWSE_RESIZE);
        _cursors[(int)ImGuiMouseCursor.Hand] = (nint)SDL_CreateSystemCursor(SDL_SystemCursor.SDL_SYSTEM_CURSOR_POINTER);
        _cursors[(int)ImGuiMouseCursor.Wait] = (nint)SDL_CreateSystemCursor(SDL_SystemCursor.SDL_SYSTEM_CURSOR_WAIT);
        _cursors[(int)ImGuiMouseCursor.Progress] = (nint)SDL_CreateSystemCursor(SDL_SystemCursor.SDL_SYSTEM_CURSOR_PROGRESS);
        _cursors[(int)ImGuiMouseCursor.NotAllowed] = (nint)SDL_CreateSystemCursor(SDL_SystemCursor.SDL_SYSTEM_CURSOR_NOT_ALLOWED);
    }

    /// <summary>UI scale for this window: display content scale over pixel density (1.5 at 150 % on Windows).</summary>
    public static float ContentScale(SDL_Window* window)
    {
        var scale = SDL_GetWindowDisplayScale(window) / MathF.Max(SDL_GetWindowPixelDensity(window), 1e-3f);
        if (scale <= 0f || !float.IsFinite(scale))
            return 1f;
        return scale;
    }

    /// <summary>Feeds one SDL event to ImGui.</summary>
    public void HandleEvent(in SDL_Event e)
    {
        var io = ImGui.GetIO();
        switch ((SDL_EventType)e.type)
        {
            case SDL_EventType.SDL_EVENT_MOUSE_MOTION:
                io.AddMouseSourceEvent(ImGuiMouseSource.Mouse);
                io.AddMousePosEvent(e.motion.x, e.motion.y);
                break;
            case SDL_EventType.SDL_EVENT_MOUSE_WHEEL:
                io.AddMouseSourceEvent(ImGuiMouseSource.Mouse);
                io.AddMouseWheelEvent(-e.wheel.x, e.wheel.y);
                break;
            case SDL_EventType.SDL_EVENT_MOUSE_BUTTON_DOWN:
            case SDL_EventType.SDL_EVENT_MOUSE_BUTTON_UP:
                var button = MouseButton(e.button.button);
                if (button < 0)
                    break;
                io.AddMouseSourceEvent(ImGuiMouseSource.Mouse);
                io.AddMouseButtonEvent(button, e.button.down);
                break;
            case SDL_EventType.SDL_EVENT_TEXT_INPUT:
                io.AddInputCharactersUTF8(e.text.text);
                break;
            case SDL_EventType.SDL_EVENT_KEY_DOWN:
            case SDL_EventType.SDL_EVENT_KEY_UP:
                AddModifiers(io, e.key.mod);
                var key = MapKey(e.key.key, e.key.scancode);
                if (key != ImGuiKey.None)
                    io.AddKeyEvent(key, e.key.down);
                break;
            case SDL_EventType.SDL_EVENT_WINDOW_MOUSE_LEAVE:
                io.AddMousePosEvent(-float.MaxValue, -float.MaxValue);
                break;
            case SDL_EventType.SDL_EVENT_WINDOW_FOCUS_GAINED:
                io.AddFocusEvent(true);
                break;
            case SDL_EventType.SDL_EVENT_WINDOW_FOCUS_LOST:
                io.AddFocusEvent(false);
                break;
        }
    }

    /// <summary>Sets display size, framebuffer scale and delta time for the next <see cref="ImGui.NewFrame"/>.</summary>
    public void NewFrame(double deltaSeconds)
    {
        var io = ImGui.GetIO();
        int width;
        int height;
        int pixelWidth;
        int pixelHeight;
        SDL_GetWindowSize(_window, &width, &height);
        SDL_GetWindowSizeInPixels(_window, &pixelWidth, &pixelHeight);
        io.DisplaySize = new Vector2(width, height);
        if (width > 0 && height > 0)
            io.DisplayFramebufferScale = new Vector2(pixelWidth / (float)width, pixelHeight / (float)height);
        io.DeltaTime = (float)Math.Clamp(deltaSeconds, 1e-4, 0.25);
    }

    /// <summary>Applies ImGui's wanted cursor shape (skipped during relative mouse mode, i.e. camera look).</summary>
    public void UpdateCursor()
    {
        if (SDL_GetWindowRelativeMouseMode(_window))
            return;
        var cursor = ImGui.GetMouseCursor();
        if (cursor == _lastCursor)
            return;
        _lastCursor = cursor;
        if (cursor == ImGuiMouseCursor.None || ImGui.GetIO().MouseDrawCursor)
        {
            SDL_HideCursor();
            return;
        }
        var handle = _cursors[(int)cursor];
        if (handle == 0)
            handle = _cursors[(int)ImGuiMouseCursor.Arrow];
        SDL_SetCursor((SDL_Cursor*)handle);
        SDL_ShowCursor();
    }

    /// <summary>Stops OS text input (when the tools are hidden while a text field was active).</summary>
    public void StopTextInput() => SDL_StopTextInput(_window);

    /// <summary>Starts OS text input again (shown again while a text field is active).</summary>
    public void StartTextInput() => SDL_StartTextInput(_window);

    private static int MouseButton(byte button)
    {
        switch ((int)button)
        {
            case SDL_BUTTON_LEFT:
                return 0;
            case SDL_BUTTON_RIGHT:
                return 1;
            case SDL_BUTTON_MIDDLE:
                return 2;
            case SDL_BUTTON_X1:
                return 3;
            case SDL_BUTTON_X2:
                return 4;
            default:
                return -1;
        }
    }

    private static void AddModifiers(ImGuiIOPtr io, SDL_Keymod mod)
    {
        io.AddKeyEvent(ImGuiKey.ModCtrl, (mod & SDL_Keymod.SDL_KMOD_CTRL) != 0);
        io.AddKeyEvent(ImGuiKey.ModShift, (mod & SDL_Keymod.SDL_KMOD_SHIFT) != 0);
        io.AddKeyEvent(ImGuiKey.ModAlt, (mod & SDL_Keymod.SDL_KMOD_ALT) != 0);
        io.AddKeyEvent(ImGuiKey.ModSuper, (mod & SDL_Keymod.SDL_KMOD_GUI) != 0);
    }

    /// <summary>Letters and digits by key code (layout aware, so Ctrl+Z follows the keyboard layout), the rest by scancode.</summary>
    internal static ImGuiKey MapKey(SDL_Keycode keycode, SDL_Scancode scancode)
    {
        var code = (uint)keycode;
        if (code >= 'a' && code <= 'z')
            return ImGuiKey.A + (int)(code - 'a');
        if (code >= '0' && code <= '9')
            return ImGuiKey.Key0 + (int)(code - '0');
        if (scancode >= SDL_Scancode.SDL_SCANCODE_F1 && scancode <= SDL_Scancode.SDL_SCANCODE_F12)
            return ImGuiKey.F1 + (scancode - SDL_Scancode.SDL_SCANCODE_F1);
        return scancode switch
        {
            SDL_Scancode.SDL_SCANCODE_TAB => ImGuiKey.Tab,
            SDL_Scancode.SDL_SCANCODE_LEFT => ImGuiKey.LeftArrow,
            SDL_Scancode.SDL_SCANCODE_RIGHT => ImGuiKey.RightArrow,
            SDL_Scancode.SDL_SCANCODE_UP => ImGuiKey.UpArrow,
            SDL_Scancode.SDL_SCANCODE_DOWN => ImGuiKey.DownArrow,
            SDL_Scancode.SDL_SCANCODE_PAGEUP => ImGuiKey.PageUp,
            SDL_Scancode.SDL_SCANCODE_PAGEDOWN => ImGuiKey.PageDown,
            SDL_Scancode.SDL_SCANCODE_HOME => ImGuiKey.Home,
            SDL_Scancode.SDL_SCANCODE_END => ImGuiKey.End,
            SDL_Scancode.SDL_SCANCODE_INSERT => ImGuiKey.Insert,
            SDL_Scancode.SDL_SCANCODE_DELETE => ImGuiKey.Delete,
            SDL_Scancode.SDL_SCANCODE_BACKSPACE => ImGuiKey.Backspace,
            SDL_Scancode.SDL_SCANCODE_SPACE => ImGuiKey.Space,
            SDL_Scancode.SDL_SCANCODE_RETURN => ImGuiKey.Enter,
            SDL_Scancode.SDL_SCANCODE_KP_ENTER => ImGuiKey.KeypadEnter,
            SDL_Scancode.SDL_SCANCODE_ESCAPE => ImGuiKey.Escape,
            SDL_Scancode.SDL_SCANCODE_MINUS => ImGuiKey.Minus,
            SDL_Scancode.SDL_SCANCODE_EQUALS => ImGuiKey.Equal,
            SDL_Scancode.SDL_SCANCODE_PERIOD => ImGuiKey.Period,
            SDL_Scancode.SDL_SCANCODE_COMMA => ImGuiKey.Comma,
            SDL_Scancode.SDL_SCANCODE_SLASH => ImGuiKey.Slash,
            SDL_Scancode.SDL_SCANCODE_LCTRL => ImGuiKey.LeftCtrl,
            SDL_Scancode.SDL_SCANCODE_RCTRL => ImGuiKey.RightCtrl,
            SDL_Scancode.SDL_SCANCODE_LSHIFT => ImGuiKey.LeftShift,
            SDL_Scancode.SDL_SCANCODE_RSHIFT => ImGuiKey.RightShift,
            SDL_Scancode.SDL_SCANCODE_LALT => ImGuiKey.LeftAlt,
            SDL_Scancode.SDL_SCANCODE_RALT => ImGuiKey.RightAlt,
            SDL_Scancode.SDL_SCANCODE_LGUI => ImGuiKey.LeftSuper,
            SDL_Scancode.SDL_SCANCODE_RGUI => ImGuiKey.RightSuper,
            _ => ImGuiKey.None,
        };
    }

    /// <summary>
    /// ImGui wants the IME at the caret (WantVisible) or keyboard text input (WantTextInput): position the OS IME window
    /// and start SDL text input; otherwise stop it so plain keys stay game keys.
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SetImeData(ImGuiContext* context, ImGuiViewport* viewport, ImGuiPlatformImeData* data)
    {
        var window = (SDL_Window*)ImGui.GetPlatformIO().PlatformImeUserData;
        if (window == null)
            return;
        if (data->WantVisible == 0 && data->WantTextInput == 0)
        {
            SDL_StopTextInput(window);
            return;
        }
        if (data->WantVisible != 0)
        {
            var rect = new SDL_Rect { x = (int)(data->InputPos.X - viewport->Pos.X), y = (int)(data->InputPos.Y - viewport->Pos.Y), w = 1, h = (int)data->InputLineHeight };
            SDL_SetTextInputArea(window, &rect, 0);
        }
        SDL_StartTextInput(window);
    }

    public void Dispose()
    {
        var platform = ImGui.GetPlatformIO();
        platform.PlatformSetImeDataFn = null;
        platform.PlatformImeUserData = null;
        SDL_StopTextInput(_window);
        for (var i = 0; i < _cursors.Length; i++)
        {
            if (_cursors[i] != 0)
                SDL_DestroyCursor((SDL_Cursor*)_cursors[i]);
            _cursors[i] = 0;
        }
    }
}
