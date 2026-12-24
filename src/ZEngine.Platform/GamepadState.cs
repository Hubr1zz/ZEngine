using SDL;

namespace ZEngine.Platform;

/// <summary>Buttons and axes of one gamepad, in SDL's positional layout (south = Xbox A, PlayStation cross).</summary>
public sealed class GamepadState
{
    private readonly float[] _axes = new float[(int)SDL_GamepadAxis.SDL_GAMEPAD_AXIS_COUNT];
    private uint _buttons;

    /// <summary>No gamepad: everything released and centered. Never written.</summary>
    internal static GamepadState Neutral { get; } = new();

    internal bool IsDown(SDL_GamepadButton button) => (_buttons & 1u << (int)button) != 0;

    /// <summary>Sticks in [-1, 1] with y down as SDL reports it, triggers in [0, 1]; no dead zone applied.</summary>
    internal float Axis(SDL_GamepadAxis axis) => _axes[(int)axis];

    internal void SetButton(SDL_GamepadButton button, bool down)
    {
        var bit = 1u << (int)button;
        _buttons = down ? _buttons | bit : _buttons & ~bit;
    }

    internal void SetAxis(SDL_GamepadAxis axis, float value) => _axes[(int)axis] = Math.Clamp(value, -1f, 1f);

    internal void Clear()
    {
        _buttons = 0;
        Array.Clear(_axes);
    }

    /// <summary>One bit per held button, then one per axis pushed further than <paramref name="axisThreshold"/>.</summary>
    internal ulong Engaged(float axisThreshold)
    {
        ulong engaged = _buttons;
        for (var i = 0; i < _axes.Length; i++)
        {
            if (MathF.Abs(_axes[i]) > axisThreshold)
                engaged |= 1ul << 32 + i;
        }
        return engaged;
    }
}
