using System.Globalization;
using System.Numerics;

namespace ZEngine.Core;

/// <summary>
/// Marks a type whose instance fields are simulation state (docs/模拟状态与回放格式.md 2.1 节). Every instance field and
/// auto-property of it must say what it is: <see cref="StateFieldAttribute"/> (written and read by generated code),
/// <see cref="StateByHandAttribute"/> (state the type writes and reads itself) or <see cref="NotStateAttribute"/>; one
/// without any of them does not compile (ZE0041), so a field can no longer be left out of both the writer and the reader.
/// For a <c>partial</c> type with at least one <see cref="StateFieldAttribute"/>, ZEngine.Analyzers generates
/// <c>WriteState(ParamWriter, string prefix)</c>, <c>LoadState(ParamReader, string prefix)</c> (fills an existing object;
/// not for types with init-only members), <c>static ReadState(ParamReader, string prefix)</c> (types with a parameterless
/// constructor) and the hook <c>partial void OnStateRead(ParamReader, string prefix)</c>, called after the members were
/// read, for range checks and derived data. No reflection: JIT and Native AOT run the same code.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class StateAttribute : Attribute;

/// <summary>
/// A member that is state, on a field or auto-property of a <see cref="StateAttribute"/> type. <paramref name="key"/> is
/// written out in full (segments of <c>[a-z0-9_]</c> joined by dots, after the prefix the type is written under), so
/// renaming the member never changes the format. Without a key the member must be another state type, whose keys are then
/// written under the same prefix. Supported: bool (<c>0</c>/<c>1</c>), integers, float (finite), string, enums (snake case
/// names), <c>Vector2/3/4</c> and <c>Quaternion</c> (<c>key.x</c> …), structs with <c>static bool TryParse(string, out T)</c>
/// and <c>ToString()</c>, other state types (<c>key.</c> as their prefix), and arrays, <c>List</c> and
/// <c>ImmutableArray</c> of these (<c>key.&lt;i&gt;</c> plus a count). Members are read in the order they are declared.
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
public sealed class StateFieldAttribute : Attribute
{
    public StateFieldAttribute()
    {
    }

    public StateFieldAttribute(string key)
    {
        Key = key;
    }

    public string? Key { get; }

    /// <summary>Collections: key of the element count; <c>&lt;key&gt;_count</c> when not given.</summary>
    public string? CountKey { get; set; }

    /// <summary>
    /// Collections: name of an int member (<c>nameof</c>) that gives the element count, for collections whose length
    /// follows from something else in the world. No count key is written; writing another number of elements throws.
    /// </summary>
    public string? Length { get; set; }

    /// <summary>Collections: most elements accepted when reading (default 65536), so a damaged count cannot allocate without bound.</summary>
    public int MaxCount { get; set; } = 65536;

    /// <summary>
    /// Name of a bool member (<c>nameof</c>): the member is only written and read while it is true, and keeps the value it
    /// had otherwise. The condition may depend on members declared before this one.
    /// </summary>
    public string? When { get; set; }
}

/// <summary>A member that is state which the type's own code writes and reads, because the generator cannot express its keys. <paramref name="reason"/> says where.</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
public sealed class StateByHandAttribute(string reason) : Attribute
{
    public string Reason { get; } = reason;
}

/// <summary>
/// A member that is not state: derived from state, scratch memory of one tick, or a reference to something that is in the
/// state elsewhere. <paramref name="reason"/> says which. A wrong claim shows up in the state contract test of the game: a
/// run continued from a saved state then ends differently.
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
public sealed class NotStateAttribute(string reason) : Attribute
{
    public string Reason { get; } = reason;
}

/// <summary>
/// State that generic code can write and read, such as the entities of an <c>EntityStore</c>. ZEngine.Analyzers implements it
/// for every <see cref="StateAttribute"/> type it generates <c>WriteState</c> and <c>ReadState</c> for; nobody writes it by hand.
/// A static interface member instead of reflection, so it works the same under Native AOT.
/// </summary>
public interface IStateText<TSelf> where TSelf : IStateText<TSelf>
{
    void WriteState(ParamWriter writer, string prefix);

    static abstract TSelf ReadState(ParamReader reader, string prefix);
}

/// <summary>What generated state code calls for the value forms that take more than one <see cref="ParamWriter"/> or <see cref="ParamReader"/> call.</summary>
public static class StateText
{
    /// <summary>Key of element <paramref name="index"/> of the collection <paramref name="key"/>: <c>&lt;prefix&gt;&lt;key&gt;.&lt;index&gt;</c>.</summary>
    public static string Element(string prefix, string key, int index) => string.Concat(prefix, key, ".", index.ToString(CultureInfo.InvariantCulture));

    public static void Write(ParamWriter writer, string key, Vector2 value)
    {
        writer.Set(key + ".x", value.X);
        writer.Set(key + ".y", value.Y);
    }

    public static void Write(ParamWriter writer, string key, Vector3 value)
    {
        writer.Set(key + ".x", value.X);
        writer.Set(key + ".y", value.Y);
        writer.Set(key + ".z", value.Z);
    }

    public static void Write(ParamWriter writer, string key, Vector4 value)
    {
        writer.Set(key + ".x", value.X);
        writer.Set(key + ".y", value.Y);
        writer.Set(key + ".z", value.Z);
        writer.Set(key + ".w", value.W);
    }

    public static void Write(ParamWriter writer, string key, Quaternion value)
    {
        writer.Set(key + ".x", value.X);
        writer.Set(key + ".y", value.Y);
        writer.Set(key + ".z", value.Z);
        writer.Set(key + ".w", value.W);
    }

    public static Vector2 ReadVector2(ParamReader reader, string key) => new(ReadFinite(reader, key + ".x"), ReadFinite(reader, key + ".y"));

    public static Vector3 ReadVector3(ParamReader reader, string key) => new(ReadFinite(reader, key + ".x"), ReadFinite(reader, key + ".y"), ReadFinite(reader, key + ".z"));

    public static Vector4 ReadVector4(ParamReader reader, string key) => new(ReadFinite(reader, key + ".x"), ReadFinite(reader, key + ".y"), ReadFinite(reader, key + ".z"), ReadFinite(reader, key + ".w"));

    public static Quaternion ReadQuaternion(ParamReader reader, string key) => new(ReadFinite(reader, key + ".x"), ReadFinite(reader, key + ".y"), ReadFinite(reader, key + ".z"), ReadFinite(reader, key + ".w"));

    /// <summary>A float that must be finite: NaN or infinity would spread into every later tick.</summary>
    public static float ReadFinite(ParamReader reader, string key)
    {
        var value = reader.GetFloat(key);
        if (!float.IsFinite(value))
            throw new FormatException($"{reader.Prefix}{key} must be finite");
        return value;
    }

    /// <summary><c>0</c> or <c>1</c>.</summary>
    public static bool ReadBool(ParamReader reader, string key) => reader.GetString(key) switch
    {
        "0" => false,
        "1" => true,
        _ => throw Invalid(reader, key, "0 or 1"),
    };

    /// <summary>An integer within <paramref name="min"/>..<paramref name="max"/>.</summary>
    public static long ReadInteger(ParamReader reader, string key, long min, long max)
    {
        var value = reader.GetInt64(key);
        if (value < min || value > max)
            throw Invalid(reader, key, string.Create(CultureInfo.InvariantCulture, $"{min}..{max}"));
        return value;
    }

    /// <summary>The element count of a collection: 0..<paramref name="max"/>.</summary>
    public static int ReadCount(ParamReader reader, string key, int max) => (int)ReadInteger(reader, key, 0, max);

    /// <summary>The error of a value that is there but is not <paramref name="expected"/>, in the words <see cref="ParamReader"/> uses.</summary>
    public static FormatException Invalid(ParamReader reader, string key, string expected) => new($"key '{reader.Prefix}{key}' must be {expected}");
}
