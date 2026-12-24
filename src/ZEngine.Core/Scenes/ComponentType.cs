using System.Globalization;

namespace ZEngine.Core.Scenes;

/// <summary>What a component field holds; decides how the editor draws it.</summary>
public enum FieldKind
{
    Bool,
    Int,
    UInt64,
    Float,
    Vector2,
    Vector3,
    Vector4,
    Color,
    Enum,
    String,
    Asset,
    Entity,
}

/// <summary>Text of a field of <typeparamref name="T"/>. Generated.</summary>
public delegate string FieldFormatter<T>(in T component) where T : struct;

/// <summary>Reads text into a field of <typeparamref name="T"/>; false when it is malformed. Generated.</summary>
public delegate bool FieldParser<T>(ref T component, string text) where T : struct;

/// <summary>One field of a component as text tools and the editor see it: key, kind, default, unit, range and hint.</summary>
public abstract class ComponentField
{
    private protected ComponentField(string name, FieldKind kind)
    {
        Name = name;
        Kind = kind;
    }

    /// <summary>The last segment of the key in scene text.</summary>
    public string Name { get; }

    public FieldKind Kind { get; }

    /// <summary>The default value as scene text.</summary>
    public string DefaultText { get; private protected set; } = "";

    public string Unit { get; init; } = "";

    public double Min { get; init; } = double.NegativeInfinity;

    public double Max { get; init; } = double.PositiveInfinity;

    public string Hint { get; init; } = "";

    /// <summary>The allowed values of an <see cref="FieldKind.Enum"/> field, in declaration order.</summary>
    public IReadOnlyList<string> Options { get; init; } = [];

    /// <summary>Allowed extensions of an <see cref="FieldKind.Asset"/> field, separated by spaces.</summary>
    public string AssetExtensions { get; init; } = "";

    /// <summary>Checks form, range and options; <paramref name="error"/> says what is expected.</summary>
    public bool IsValid(string text, out string error)
    {
        error = "";
        if (!ParamDocument.IsValidValue(text) || !CanParse(text))
        {
            error = $"'{text}' is not {Expected}";
            return false;
        }
        if (Kind == FieldKind.Asset && text != EntityRef.None && !HasAllowedExtension(text))
        {
            error = $"'{text}' must end with one of {AssetExtensions}";
            return false;
        }
        if (IsInRange(text))
            return true;
        error = $"'{text}' is outside {Number(Min)}..{Number(Max)}";
        return false;
    }

    private protected abstract bool CanParse(string text);

    private string Expected => Kind switch
    {
        FieldKind.Bool => "0 or 1",
        FieldKind.Int => "a whole number",
        FieldKind.UInt64 => "a whole number from 0",
        FieldKind.Float => "a finite number",
        FieldKind.Vector2 => "2 finite numbers",
        FieldKind.Vector3 or FieldKind.Color => "3 finite numbers",
        FieldKind.Vector4 => "4 finite numbers",
        FieldKind.Enum => "one of " + string.Join(", ", Options),
        FieldKind.Entity => "an entity id (entity.name) or none",
        _ => "a one-line text without '#'",
    };

    private bool HasAllowedExtension(string text) => AssetExtensions.Length == 0 || AssetExtensions.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(extension => text.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    private bool IsInRange(string text)
    {
        if (double.IsNegativeInfinity(Min) && double.IsPositiveInfinity(Max))
            return true;
        foreach (var part in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // Compared as the float it becomes, so a limit like 0.1 includes the text 0.1.
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || (float)value < (float)Min || (float)value > (float)Max)
                return false;
        }
        return true;
    }

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}

/// <summary>A field of <typeparamref name="T"/> with its generated text conversion.</summary>
public sealed class ComponentField<T> : ComponentField where T : struct
{
    private readonly FieldFormatter<T> _format;
    private readonly FieldParser<T> _parse;

    public ComponentField(string name, FieldKind kind, FieldFormatter<T> format, FieldParser<T> parse) : base(name, kind)
    {
        _format = format;
        _parse = parse;
    }

    public string Format(in T component) => _format(component);

    /// <summary>Reads <paramref name="text"/> into the component; false when malformed or out of range.</summary>
    public bool TrySet(ref T component, string text, out string error) => IsValid(text, out error) && _parse(ref component, text);

    internal void SetDefault(in T component) => DefaultText = _format(component);

    private protected override bool CanParse(string text)
    {
        var probe = default(T);
        return _parse(ref probe, text);
    }
}

/// <summary>A component as tools see it: id, hint and field table (fields in the order scene text lists them).</summary>
public abstract class ComponentType
{
    private protected ComponentType(string id, string hint, Type dataType)
    {
        Id = id;
        Hint = hint;
        DataType = dataType;
    }

    /// <summary>The segment before the field name in scene text, e.g. <c>light</c>.</summary>
    public string Id { get; }

    public string Hint { get; }

    /// <summary>The C# struct.</summary>
    public Type DataType { get; }

    /// <summary>In declaration order, the order an editor shows them in; scene text sorts by name.</summary>
    public abstract IReadOnlyList<ComponentField> Fields { get; }

    public ComponentField? Find(string name)
    {
        foreach (var field in Fields)
        {
            if (field.Name == name)
                return field;
        }
        return null;
    }

    /// <summary>The struct with <paramref name="values"/> (valid text per field name); fields not listed keep their default.</summary>
    internal abstract object Read(IEnumerable<KeyValuePair<string, string>> values);
}

/// <summary>Generated description of the component struct <typeparamref name="T"/>.</summary>
public sealed class ComponentType<T> : ComponentType where T : struct
{
    private readonly ComponentField<T>[] _fields;
    private readonly T _default;

    public ComponentType(string id, string hint, T defaultValue, ComponentField<T>[] fields) : base(id, hint, typeof(T))
    {
        _default = defaultValue;
        _fields = [.. fields];
        foreach (var field in _fields)
            field.SetDefault(defaultValue);
    }

    public T Default => _default;

    public override IReadOnlyList<ComponentField<T>> Fields => _fields;

    /// <summary>Text of every field of <paramref name="component"/>, in scene order.</summary>
    public IEnumerable<KeyValuePair<string, string>> Write(T component) => _fields.Select(field => new KeyValuePair<string, string>(field.Name, field.Format(component)));

    internal override object Read(IEnumerable<KeyValuePair<string, string>> values)
    {
        var component = _default;
        foreach (var (name, text) in values)
        {
            var field = Array.Find(_fields, field => field.Name == name) ?? throw new FormatException($"component '{Id}' has no field '{name}'");
            if (!field.TrySet(ref component, text, out var error))
                throw new FormatException($"{Id}.{name}: {error}");
        }
        return component;
    }
}
