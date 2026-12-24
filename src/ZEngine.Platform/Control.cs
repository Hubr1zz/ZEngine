using System.Numerics;
using SDL;
using static SDL.SDL3;

namespace ZEngine.Platform;

internal enum ControlDevice
{
    Keyboard,
    Mouse,
    Gamepad,
}

/// <summary>What <see cref="Control.Code"/> means.</summary>
internal enum ControlSource
{
    /// <summary>SDL scancode.</summary>
    Key,

    /// <summary>SDL button number.</summary>
    MouseButton,

    /// <summary>1 away from the user, -1 towards; held for the frame of the notch.</summary>
    MouseWheel,

    /// <summary>0 = x, 1 = y (up positive); speed in thousands of pixels per second.</summary>
    MouseAxis,

    /// <summary>Both mouse axes.</summary>
    MouseMotion,

    /// <summary>SDL gamepad button.</summary>
    PadButton,

    /// <summary>SDL gamepad axis of a trigger, 0..1.</summary>
    PadTrigger,

    /// <summary>SDL gamepad axis of a stick; y up positive.</summary>
    PadAxis,

    /// <summary>One half of a stick axis as 0..1: the SDL axis times 2, plus 1 for the half where the SDL value is positive.</summary>
    PadHalfAxis,

    /// <summary>SDL x axis of the stick; y follows it.</summary>
    PadStick,

    /// <summary>The four directional buttons as one 2D value.</summary>
    PadDpad,
}

/// <summary>The values a control can give; decides which actions it can be bound to.</summary>
internal enum ControlShape
{
    Button,

    /// <summary>Analog 0..1.</summary>
    Level,

    /// <summary>Analog -1..1.</summary>
    Axis,

    /// <summary>Two axes.</summary>
    Stick,
}

/// <summary>One physical control of the keyboard, the mouse or a gamepad, and its readable name in input maps.</summary>
internal readonly record struct Control(ControlSource Source, int Code)
{
    private const float PixelsPerSecond = 1000f;

    private static readonly Dictionary<string, Control> _keys = KeyNames();

    private static readonly Dictionary<string, Control> _mouse = new(StringComparer.Ordinal)
    {
        ["left"] = new(ControlSource.MouseButton, SDL_BUTTON_LEFT),
        ["right"] = new(ControlSource.MouseButton, SDL_BUTTON_RIGHT),
        ["middle"] = new(ControlSource.MouseButton, SDL_BUTTON_MIDDLE),
        ["x1"] = new(ControlSource.MouseButton, SDL_BUTTON_X1),
        ["x2"] = new(ControlSource.MouseButton, SDL_BUTTON_X2),
        ["wheel_up"] = new(ControlSource.MouseWheel, 1),
        ["wheel_down"] = new(ControlSource.MouseWheel, -1),
        ["move"] = new(ControlSource.MouseMotion, 0),
        ["move_x"] = new(ControlSource.MouseAxis, 0),
        ["move_y"] = new(ControlSource.MouseAxis, 1),
    };

    private static readonly Dictionary<string, Control> _pad = PadNames();

    public ControlShape Shape
    {
        get
        {
            switch (Source)
            {
                case ControlSource.PadTrigger:
                case ControlSource.PadHalfAxis:
                    return ControlShape.Level;
                case ControlSource.PadAxis:
                case ControlSource.MouseAxis:
                    return ControlShape.Axis;
                case ControlSource.PadStick:
                case ControlSource.PadDpad:
                case ControlSource.MouseMotion:
                    return ControlShape.Stick;
                default:
                    return ControlShape.Button;
            }
        }
    }

    /// <summary>A stick or trigger: never quite at rest, so it needs a dead zone.</summary>
    public bool NeedsDeadZone => Source is ControlSource.PadTrigger or ControlSource.PadAxis or ControlSource.PadHalfAxis or ControlSource.PadStick;

    /// <summary>Mouse movement, which the player's mouse sensitivity and inversion change.</summary>
    public bool IsMouseMotion => Source is ControlSource.MouseMotion or ControlSource.MouseAxis;

    /// <summary>The up-down axis alone.</summary>
    public bool IsVerticalAxis => Source == ControlSource.MouseAxis && Code == 1 || Source == ControlSource.PadAxis && Code is (int)SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFTY or (int)SDL_GamepadAxis.SDL_GAMEPAD_AXIS_RIGHTY;

    /// <summary>A whole stick or one of its axes, which the player's stick sensitivity and inversion change.</summary>
    public bool IsStickMotion => Source is ControlSource.PadStick or ControlSource.PadAxis;

    public static bool TryParse(ControlDevice device, string name, out Control control) => NamesOf(device).TryGetValue(name, out control);

    /// <summary>Every control name of the device.</summary>
    public static IReadOnlyCollection<string> Names(ControlDevice device) => NamesOf(device).Keys;

    /// <summary>The raw value: x only, except for a <see cref="ControlShape.Stick"/>. <paramref name="seconds"/> is the frame time (mouse motion is a speed).</summary>
    public Vector2 Read(Input input, float seconds)
    {
        var pad = input.Gamepad;
        switch (Source)
        {
            case ControlSource.Key:
                return Digital(input.IsActive((SDL_Scancode)Code));
            case ControlSource.MouseButton:
                return Digital(input.IsMouseActive(Code));
            case ControlSource.MouseWheel:
                return Digital(input.MouseWheel * Code > 0f);
            case ControlSource.MouseMotion:
                return MouseSpeed(input, seconds);
            case ControlSource.MouseAxis:
                return new Vector2(MouseSpeed(input, seconds)[Code], 0f);
            case ControlSource.PadButton:
                return Digital(pad.IsDown((SDL_GamepadButton)Code));
            case ControlSource.PadTrigger:
                return new Vector2(pad.Axis((SDL_GamepadAxis)Code), 0f);
            case ControlSource.PadAxis:
                return new Vector2(StickAxis(pad, Code), 0f);
            case ControlSource.PadHalfAxis:
                var half = pad.Axis((SDL_GamepadAxis)(Code / 2));
                return new Vector2(MathF.Max(Code % 2 == 1 ? half : -half, 0f), 0f);
            case ControlSource.PadStick:
                return new Vector2(StickAxis(pad, Code), StickAxis(pad, Code + 1));
            case ControlSource.PadDpad:
                return new Vector2(Direction(pad, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_RIGHT, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_LEFT), Direction(pad, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_UP, SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_DOWN));
            default:
                throw new InvalidOperationException($"unknown control source {Source}");
        }
    }

    private static Vector2 Digital(bool down) => down ? Vector2.UnitX : Vector2.Zero;

    private static float Direction(GamepadState pad, SDL_GamepadButton positive, SDL_GamepadButton negative) => Digital(pad.IsDown(positive)).X - Digital(pad.IsDown(negative)).X;

    private static float StickAxis(GamepadState pad, int axis)
    {
        var value = pad.Axis((SDL_GamepadAxis)axis);
        if ((SDL_GamepadAxis)axis is SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFTY or SDL_GamepadAxis.SDL_GAMEPAD_AXIS_RIGHTY)
            return -value;
        return value;
    }

    private static Vector2 MouseSpeed(Input input, float seconds)
    {
        if (seconds <= 0f)
            return Vector2.Zero;
        return new Vector2(input.MouseMotion.X, -input.MouseMotion.Y) / (seconds * PixelsPerSecond);
    }

    private static Dictionary<string, Control> NamesOf(ControlDevice device) => device switch
    {
        ControlDevice.Keyboard => _keys,
        ControlDevice.Mouse => _mouse,
        _ => _pad,
    };

    // SDL's key names in lower case with '_' for spaces ("Left Shift" -> left_shift), except keys named by a symbol.
    private static Dictionary<string, Control> KeyNames()
    {
        var names = new Dictionary<string, Control>(StringComparer.Ordinal)
        {
            ["enter"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_RETURN),
            ["minus"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_MINUS),
            ["equals"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_EQUALS),
            ["left_bracket"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_LEFTBRACKET),
            ["right_bracket"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_RIGHTBRACKET),
            ["backslash"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_BACKSLASH),
            ["semicolon"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_SEMICOLON),
            ["apostrophe"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_APOSTROPHE),
            ["grave"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_GRAVE),
            ["comma"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_COMMA),
            ["period"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_PERIOD),
            ["slash"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_SLASH),
            ["keypad_divide"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_KP_DIVIDE),
            ["keypad_multiply"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_KP_MULTIPLY),
            ["keypad_minus"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_KP_MINUS),
            ["keypad_plus"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_KP_PLUS),
            ["keypad_period"] = new(ControlSource.Key, (int)SDL_Scancode.SDL_SCANCODE_KP_PERIOD),
        };
        for (var scancode = (SDL_Scancode)1; scancode < SDL_Scancode.SDL_SCANCODE_COUNT; scancode++)
        {
            var name = (SDL_GetScancodeName(scancode) ?? "").ToLowerInvariant().Replace(' ', '_');
            if (name.Length > 0 && name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_'))
                names.TryAdd(name, new(ControlSource.Key, (int)scancode));
        }
        return names;
    }

    private static Dictionary<string, Control> PadNames()
    {
        var names = new Dictionary<string, Control>(StringComparer.Ordinal)
        {
            ["south"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_SOUTH),
            ["east"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_EAST),
            ["west"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_WEST),
            ["north"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_NORTH),
            ["back"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_BACK),
            ["start"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_START),
            ["left_stick_press"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_LEFT_STICK),
            ["right_stick_press"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_RIGHT_STICK),
            ["left_shoulder"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_LEFT_SHOULDER),
            ["right_shoulder"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_RIGHT_SHOULDER),
            ["dpad_up"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_UP),
            ["dpad_down"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_DOWN),
            ["dpad_left"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_LEFT),
            ["dpad_right"] = Button(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_DPAD_RIGHT),
            ["left_trigger"] = new(ControlSource.PadTrigger, (int)SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFT_TRIGGER),
            ["right_trigger"] = new(ControlSource.PadTrigger, (int)SDL_GamepadAxis.SDL_GAMEPAD_AXIS_RIGHT_TRIGGER),
            ["dpad"] = new(ControlSource.PadDpad, 0),
        };
        AddStick(names, "left_stick", SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFTX);
        AddStick(names, "right_stick", SDL_GamepadAxis.SDL_GAMEPAD_AXIS_RIGHTX);
        return names;
    }

    private static Control Button(SDL_GamepadButton button) => new(ControlSource.PadButton, (int)button);

    private static void AddStick(Dictionary<string, Control> names, string stick, SDL_GamepadAxis xAxis)
    {
        var x = (int)xAxis;
        names[stick] = new(ControlSource.PadStick, x);
        names[stick + "_x"] = new(ControlSource.PadAxis, x);
        names[stick + "_y"] = new(ControlSource.PadAxis, x + 1);
        names[stick + "_left"] = new(ControlSource.PadHalfAxis, x * 2);
        names[stick + "_right"] = new(ControlSource.PadHalfAxis, x * 2 + 1);
        names[stick + "_up"] = new(ControlSource.PadHalfAxis, (x + 1) * 2);
        names[stick + "_down"] = new(ControlSource.PadHalfAxis, (x + 1) * 2 + 1);
    }
}
