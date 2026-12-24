namespace ZEngine;

/// <summary>
/// Declares the reference id of a declaration (D17, <c>docs/并行开发设计.md</c> 4.4), e.g. <c>[Id("creature.field")]</c>.
/// The id is written out, never derived from the C# name, so renaming the type or member does not change it. Change an
/// id only with <c>ZTestbed ids rename</c>; remove one with <c>ZTestbed ids delete</c>. ZEngine.Analyzers checks the form
/// (a plain string literal), the format (<see cref="IsValid"/>), duplicates and reserved names (<c>ids/*.ids</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Enum | AttributeTargets.Field | AttributeTargets.Property | AttributeTargets.Delegate, AllowMultiple = false, Inherited = false)]
public sealed class IdAttribute : Attribute
{
    public IdAttribute(string value)
    {
        Value = value;
    }

    public string Value { get; }

    /// <summary>Two or more segments joined by '.', each <c>[a-z][a-z0-9_]*</c>; the first is the module, e.g. <c>player.move_x</c>.</summary>
    public static bool IsValid(string id)
    {
        var segments = id.Split('.');
        if (segments.Length < 2)
            return false;
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment[0] is < 'a' or > 'z')
                return false;
            if (!segment.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_'))
                return false;
        }
        return true;
    }

    /// <summary>The module prefix: the first segment of <paramref name="id"/>.</summary>
    public static string ModuleOf(string id)
    {
        var dot = id.IndexOf('.');
        return dot < 0 ? id : id[..dot];
    }
}
