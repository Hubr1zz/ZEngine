using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>
/// Immutable input for one tick: one integer per value slot of an <see cref="InputLayout"/>. Buttons are 0 or 1; axes are
/// quantized to <see cref="short"/> before they reach the simulation, so replays carry exact integers, never floats.
/// </summary>
public sealed class InputFrame : IEquatable<InputFrame>
{
    public const short AxisMax = short.MaxValue;

    private readonly short[] _values;

    private InputFrame(InputLayout layout, short[] values)
    {
        Layout = layout;
        _values = values;
    }

    public InputLayout Layout { get; }

    /// <summary>Raw value by slot (<see cref="InputLayout.SlotOf"/>): button 0/1, axis quantized.</summary>
    public short this[int slot] => _values[slot];

    /// <summary>All buttons released, all axes centered.</summary>
    public static InputFrame Neutral(InputLayout layout) => new(layout, new short[layout.SlotCount]);

    /// <summary>Maps [-1, 1] to [-<see cref="AxisMax"/>, <see cref="AxisMax"/>], rounding half away from zero; clamps outside, NaN gives 0.</summary>
    public static short QuantizeAxis(float value)
    {
        if (float.IsNaN(value))
            return 0;
        return (short)MathF.Round(Math.Clamp(value, -1f, 1f) * AxisMax, MidpointRounding.AwayFromZero);
    }

    /// <summary>Quantized axis back to [-1, 1]; for use inside the simulation.</summary>
    public static float AxisToFloat(short value) => value / (float)AxisMax;

    public bool GetButton(string id) => _values[SlotOf(id, InputKind.Button)] != 0;

    public short GetAxis(string id) => _values[SlotOf(id, InputKind.Axis)];

    /// <summary>Both components in [-1, 1]; for use inside the simulation. The raw integers are <c>this[slot]</c> and <c>this[slot + 1]</c>.</summary>
    public Vector2 GetAxis2D(string id)
    {
        var slot = SlotOf(id, InputKind.Axis2D);
        return new Vector2(AxisToFloat(_values[slot]), AxisToFloat(_values[slot + 1]));
    }

    public InputFrame WithButton(string id, bool pressed) => WithValue(SlotOf(id, InputKind.Button), pressed ? (short)1 : (short)0);

    public InputFrame WithAxis(string id, short value) => WithValue(SlotOf(id, InputKind.Axis), value);

    /// <summary>Quantizes <paramref name="value"/> with <see cref="QuantizeAxis"/> first.</summary>
    public InputFrame WithAxis(string id, float value) => WithAxis(id, QuantizeAxis(value));

    /// <summary>Brings <paramref name="value"/> into the unit disc (<see cref="ClampToUnit"/>), then quantizes each component with <see cref="QuantizeAxis"/>.</summary>
    public InputFrame WithAxis2D(string id, Vector2 value)
    {
        var slot = SlotOf(id, InputKind.Axis2D);
        value = ClampToUnit(value);
        return WithValue(slot, QuantizeAxis(value.X)).WithValue(slot + 1, QuantizeAxis(value.Y));
    }

    /// <summary>A vector longer than 1 scaled back to length 1 (a diagonal is not faster); NaN gives zero.</summary>
    public static Vector2 ClampToUnit(Vector2 value)
    {
        var length = value.Length();
        if (float.IsNaN(length))
            return Vector2.Zero;
        return length > 1f ? Vector2.Normalize(value) : value;
    }

    /// <summary>Copy with one slot replaced. Buttons accept 0 or 1, axes [-<see cref="AxisMax"/>, <see cref="AxisMax"/>].</summary>
    public InputFrame WithValue(int slot, short value)
    {
        var action = Layout.ActionOfSlot(slot);
        if (!IsValidValue(action.Kind, value))
            throw new ArgumentOutOfRangeException(nameof(value), value, $"invalid value for {action.Kind} '{action.Id}'");
        if (_values[slot] == value)
            return this;
        var values = (short[])_values.Clone();
        values[slot] = value;
        return new InputFrame(Layout, values);
    }

    public static bool IsValidValue(InputKind kind, short value)
    {
        if (kind == InputKind.Button)
            return value is 0 or 1;
        return value >= -AxisMax;
    }

    public bool Equals(InputFrame? other) => other is not null && ReferenceEquals(Layout, other.Layout) && _values.AsSpan().SequenceEqual(other._values);

    public override bool Equals(object? obj) => Equals(obj as InputFrame);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var value in _values)
            hash.Add(value);
        return hash.ToHashCode();
    }

    private int SlotOf(string id, InputKind kind)
    {
        var index = Layout.IndexOf(id);
        if (index < 0)
            throw new ArgumentException($"unknown input action '{id}'", nameof(id));
        if (Layout.Actions[index].Kind != kind)
            throw new ArgumentException($"input action '{id}' is a {Layout.Actions[index].Kind}, not a {kind}", nameof(id));
        return Layout.SlotOf(index);
    }
}
