using System.Numerics;
using SDL;
using static SDL.SDL3;

namespace ZEngine.Platform;

/// <summary>
/// A gamepad without hardware, for tests and UI automation: SDL reports it like a real one (connect and disconnect
/// events, buttons, sticks). Needs SDL's gamepad support running (<see cref="Gamepads"/>). Values arrive with the next
/// event pump. Creating one lets gamepads work without window focus, since automated windows often are in the background.
/// </summary>
public sealed unsafe class VirtualGamepad : IDisposable
{
    private readonly SDL_JoystickID _id;
    private SDL_Joystick* _joystick;

    public VirtualGamepad(string name)
    {
        SDL_SetHint(SDL_HINT_JOYSTICK_ALLOW_BACKGROUND_EVENTS, "1"u8);
        fixed (byte* nameUtf8 = System.Text.Encoding.UTF8.GetBytes(name + "\0"))
        {
            SDL_VirtualJoystickDesc desc = default;
            desc.version = (uint)sizeof(SDL_VirtualJoystickDesc);
            desc.type = (ushort)SDL_JoystickType.SDL_JOYSTICK_TYPE_GAMEPAD;
            desc.naxes = (ushort)SDL_GamepadAxis.SDL_GAMEPAD_AXIS_COUNT;
            desc.nbuttons = (ushort)SDL_GamepadButton.SDL_GAMEPAD_BUTTON_COUNT;
            desc.axis_mask = (1u << desc.naxes) - 1;
            desc.button_mask = (1u << desc.nbuttons) - 1;
            desc.name = nameUtf8;
            _id = SDL_AttachVirtualJoystick(&desc);
        }
        if (_id == 0)
            throw new InvalidOperationException($"SDL_AttachVirtualJoystick failed: {SDL_GetError()}");
        _joystick = SDL_OpenJoystick(_id);
        if (_joystick == null)
            throw new InvalidOperationException($"SDL_OpenJoystick failed: {SDL_GetError()}");
    }

    /// <summary>
    /// Sets a control by its input map name without <c>pad.</c>: a button (<c>south</c>, x other than 0 presses it), a
    /// trigger (<c>left_trigger</c>, x in 0..1) or a stick (<c>left_stick</c>, x right and y up in -1..1). Returns false for any other name.
    /// </summary>
    public bool Set(string control, Vector2 value)
    {
        if (!Control.TryParse(ControlDevice.Gamepad, control, out var parsed))
            return false;
        switch (parsed.Source)
        {
            case ControlSource.PadButton:
                SDL_SetJoystickVirtualButton(_joystick, parsed.Code, value.X != 0f);
                return true;
            case ControlSource.PadTrigger:
                SetAxis(parsed.Code, value.X * 2f - 1f);
                return true;
            case ControlSource.PadStick:
                SetAxis(parsed.Code, value.X);
                SetAxis(parsed.Code + 1, -value.Y);
                return true;
            default:
                return false;
        }
    }

    private void SetAxis(int axis, float value) => SDL_SetJoystickVirtualAxis(_joystick, axis, (short)MathF.Round(Math.Clamp(value, -1f, 1f) * short.MaxValue));

    /// <summary>Unplugs it.</summary>
    public void Dispose()
    {
        if (_joystick == null)
            return;
        SDL_CloseJoystick(_joystick);
        _joystick = null;
        SDL_DetachVirtualJoystick(_id);
    }
}
