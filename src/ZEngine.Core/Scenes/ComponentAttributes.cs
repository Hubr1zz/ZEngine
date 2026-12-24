namespace ZEngine.Core.Scenes;

/// <summary>
/// Marks a plain data struct as a scene component (docs/场景格式.md). ZEngine.Analyzers generates its text reading and
/// writing, its field table and its registration (<c>&lt;Module&gt;Components.Register</c>), so nothing uses reflection.
/// <see cref="Id"/> is one segment <c>[a-z][a-z0-9_]*</c>, written out and independent of the C# name; its D17 id is
/// <c>component.&lt;Id&gt;</c>. Every public field needs a <see cref="FieldAttribute"/>; defaults come from <c>new T()</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class ComponentAttribute(string id) : Attribute
{
    public string Id { get; } = id;

    /// <summary>One sentence for people (tooltip in the editor).</summary>
    public string Hint { get; set; } = "";
}

/// <summary>
/// Names a field of a <see cref="ComponentAttribute"/> struct in scene text and describes it for the editor. Supported
/// types: bool, int, ulong, float, Vector2/3/4, string, <see cref="EntityRef"/> and enums (member names in snake_case).
/// </summary>
[AttributeUsage(AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
public sealed class FieldAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    /// <summary>Unit shown after the value, e.g. <c>m</c>, <c>deg</c>, <c>cd</c>.</summary>
    public string Unit { get; set; } = "";

    /// <summary>Smallest allowed value (of every component of a vector); text outside the range is an error.</summary>
    public double Min { get; set; } = double.NegativeInfinity;

    public double Max { get; set; } = double.PositiveInfinity;

    /// <summary>One sentence for people (tooltip in the editor).</summary>
    public string Hint { get; set; } = "";

    /// <summary>A Vector3 holding a linear color: the editor shows a color picker.</summary>
    public bool Color { get; set; }

    /// <summary>A string holding an asset path relative to the repository root: the allowed extensions, e.g. <c>.glb .gltf</c>.</summary>
    public string Asset { get; set; } = "";
}
