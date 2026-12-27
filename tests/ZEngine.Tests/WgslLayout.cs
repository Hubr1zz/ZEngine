using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ZEngine.Tests;

/// <summary>One 4-byte scalar of a laid out type: where it sits, what it is ("f32", "u32", "i32") and how it is reached.</summary>
internal readonly record struct LayoutScalar(int Offset, string Kind, string Path);

/// <summary>A member of a WGSL struct, placed by the layout rules of the language.</summary>
internal sealed record WgslMember(string Name, string Type, int Offset, int Size, int Align);

/// <summary>A WGSL struct and the file that declares it. <see cref="RuntimeSized"/>: its last member is an array without a length, counted as one element.</summary>
internal sealed record WgslStruct(string File, string Name, IReadOnlyList<WgslMember> Members, int Size, int Align, bool RuntimeSized);

/// <summary>
/// Reads the struct, constant, alias and buffer declarations of WGSL files and lays the structs out as the WGSL
/// specification says (section "Alignment and Size"): the offsets a shader reads a uniform or storage buffer at.
/// A name is looked up in the file that uses it first, then in the other files, which the engine joins into one module.
/// </summary>
internal sealed partial class WgslLayout
{
    private readonly Dictionary<string, List<(string File, string Text)>> _structs = [];
    private readonly Dictionary<string, List<(string File, string Text)>> _constants = [];
    private readonly Dictionary<string, List<(string File, string Text)>> _aliases = [];
    private readonly Dictionary<(string File, string Name), WgslStruct> _laidOut = [];
    private readonly HashSet<(string File, string Name)> _elements = [];

    /// <summary>Every <c>var&lt;uniform&gt;</c> and <c>var&lt;storage&gt;</c> with its file and type.</summary>
    public List<(string File, string Name, string Type)> Buffers { get; } = [];

    public void Add(string file, string source)
    {
        source = BlockComment().Replace(LineComment().Replace(source, ""), "");
        foreach (Match match in StructPattern().Matches(source))
            Declare(_structs, match.Groups[1].Value, file, match.Groups[2].Value);
        foreach (Match match in ConstantPattern().Matches(source))
            Declare(_constants, match.Groups[1].Value, file, match.Groups[2].Value.Trim());
        foreach (Match match in AliasPattern().Matches(source))
            Declare(_aliases, match.Groups[1].Value, file, match.Groups[2].Value.Trim());
        foreach (Match match in BufferPattern().Matches(source))
            Buffers.Add((file, match.Groups[1].Value, match.Groups[2].Value.Trim()));
    }

    /// <summary>The structs that sit in a buffer, directly, as array elements or inside another such struct, by declaring file and name.</summary>
    public SortedSet<(string File, string Name)> BufferStructs()
    {
        var found = new SortedSet<(string File, string Name)>();
        foreach (var (file, _, type) in Buffers)
            Collect(file, type, false, found);
        return found;
    }

    /// <summary>Whether some buffer holds the struct as the element of an array, where its size is the distance between elements. Valid after <see cref="BufferStructs"/>.</summary>
    public bool IsArrayElement(string file, string name) => _elements.Contains((file, name));

    public bool Declares(string file, string name) => _structs.TryGetValue(name, out var entries) && entries.Exists(entry => entry.File == file);

    /// <summary>Struct <paramref name="name"/> as file <paramref name="file"/> sees it.</summary>
    public WgslStruct Struct(string file, string name)
    {
        var (declaring, body) = Find(_structs, file, name) ?? throw new InvalidOperationException($"{file}: struct '{name}' is not declared in any shader");
        if (_laidOut.TryGetValue((declaring, name), out var known))
            return known;
        var members = new List<WgslMember>();
        var offset = 0;
        var structAlign = 1;
        var runtimeSized = false;
        foreach (var text in SplitTopLevel(body))
        {
            var match = MemberPattern().Match(text);
            if (!match.Success)
                throw new InvalidOperationException($"{declaring}: struct {name}: cannot read member '{text.Trim()}'");
            var type = match.Groups[3].Value.Trim();
            var (size, align) = Measure(declaring, type);
            foreach (Match attribute in AttributePattern().Matches(match.Groups[1].Value))
            {
                if (attribute.Groups[1].Value == "size")
                    size = Evaluate(declaring, attribute.Groups[2].Value);
                if (attribute.Groups[1].Value == "align")
                    align = Evaluate(declaring, attribute.Groups[2].Value);
            }
            runtimeSized |= IsRuntimeArray(declaring, type);
            offset = RoundUp(align, offset);
            members.Add(new WgslMember(match.Groups[2].Value, type, offset, size, align));
            offset += size;
            structAlign = Math.Max(structAlign, align);
        }
        var laidOut = new WgslStruct(declaring, name, members, RoundUp(structAlign, offset), structAlign, runtimeSized);
        _laidOut[(declaring, name)] = laidOut;
        return laidOut;
    }

    /// <summary>Size and alignment of <paramref name="type"/> in bytes.</summary>
    public (int Size, int Align) Measure(string file, string type)
    {
        type = Resolve(file, type);
        if (type is "f32" or "i32" or "u32")
            return (4, 4);
        if (VectorPattern().Match(type) is { Success: true } vector)
            return MeasureVector(file, type, vector);
        if (MatrixPattern().Match(type) is { Success: true } matrix)
        {
            var (columnSize, columnAlign) = VectorLayout(int.Parse(matrix.Groups[2].Value, CultureInfo.InvariantCulture));
            return (int.Parse(matrix.Groups[1].Value, CultureInfo.InvariantCulture) * RoundUp(columnAlign, columnSize), columnAlign);
        }
        if (Generic(type, "atomic") is { } atomic)
            return Measure(file, atomic[0]);
        if (Generic(type, "array") is { } array)
        {
            var (elementSize, elementAlign) = Measure(file, array[0]);
            var stride = RoundUp(elementAlign, elementSize);
            return (stride * (array.Count > 1 ? Evaluate(file, array[1]) : 1), elementAlign);
        }
        var declared = Struct(file, type);
        return (declared.Size, declared.Align);
    }

    /// <summary>Adds every scalar of <paramref name="type"/> placed at <paramref name="offset"/>, padding left out.</summary>
    public void Flatten(string file, string type, int offset, string path, List<LayoutScalar> into)
    {
        type = Resolve(file, type);
        if (type is "f32" or "i32" or "u32")
        {
            into.Add(new LayoutScalar(offset, type, path));
            return;
        }
        if (VectorPattern().Match(type) is { Success: true } vector)
        {
            MeasureVector(file, type, vector);
            var kind = vector.Groups[2].Success ? vector.Groups[2].Value switch { "f" => "f32", "i" => "i32", _ => "u32" } : vector.Groups[3].Value;
            for (var i = 0; i < int.Parse(vector.Groups[1].Value, CultureInfo.InvariantCulture); i++)
                into.Add(new LayoutScalar(offset + i * 4, kind, $"{path}.{"xyzw"[i]}"));
            return;
        }
        if (MatrixPattern().Match(type) is { Success: true } matrix)
        {
            var rows = int.Parse(matrix.Groups[2].Value, CultureInfo.InvariantCulture);
            var (columnSize, columnAlign) = VectorLayout(rows);
            for (var column = 0; column < int.Parse(matrix.Groups[1].Value, CultureInfo.InvariantCulture); column++)
            {
                for (var row = 0; row < rows; row++)
                    into.Add(new LayoutScalar(offset + column * RoundUp(columnAlign, columnSize) + row * 4, "f32", $"{path}[{column}][{row}]"));
            }
            return;
        }
        if (Generic(type, "atomic") is { } atomic)
        {
            Flatten(file, atomic[0], offset, path, into);
            return;
        }
        if (Generic(type, "array") is { } array)
        {
            var (elementSize, elementAlign) = Measure(file, array[0]);
            for (var i = 0; i < (array.Count > 1 ? Evaluate(file, array[1]) : 1); i++)
                Flatten(file, array[0], offset + i * RoundUp(elementAlign, elementSize), $"{path}[{i}]", into);
            return;
        }
        var declared = Struct(file, type);
        foreach (var member in declared.Members)
            Flatten(declared.File, member.Type, offset + member.Offset, path.Length == 0 ? member.Name : $"{path}.{member.Name}", into);
    }

    private void Collect(string file, string type, bool element, SortedSet<(string File, string Name)> found)
    {
        type = Resolve(file, type);
        if (Generic(type, "array") is { } array)
        {
            Collect(file, array[0], true, found);
            return;
        }
        if (Find(_structs, file, type) is not { } entry)
            return;
        if (element)
            _elements.Add((entry.File, type));
        if (!found.Add((entry.File, type)))
            return;
        foreach (var member in Struct(file, type).Members)
            Collect(entry.File, member.Type, false, found);
    }

    private bool IsRuntimeArray(string file, string type) => Generic(Resolve(file, type), "array") is { Count: 1 };

    private (int Size, int Align) MeasureVector(string file, string type, Match vector)
    {
        var component = vector.Groups[2].Success ? vector.Groups[2].Value : vector.Groups[3].Value;
        if (component is not ("f" or "i" or "u" or "f32" or "i32" or "u32"))
            throw new InvalidOperationException($"{file}: '{type}' has components that are not 4 bytes wide");
        return VectorLayout(int.Parse(vector.Groups[1].Value, CultureInfo.InvariantCulture));
    }

    private static (int Size, int Align) VectorLayout(int components) => components switch { 2 => (8, 8), 3 => (12, 16), _ => (16, 16) };

    private string Resolve(string file, string type)
    {
        type = Whitespace().Replace(type, "");
        while (Find(_aliases, file, type) is { } alias)
            type = Whitespace().Replace(alias.Text, "");
        return type;
    }

    /// <summary>The arguments of <c>name&lt;...&gt;</c>, null when <paramref name="type"/> is something else.</summary>
    private static List<string>? Generic(string type, string name)
    {
        if (!type.StartsWith(name + "<", StringComparison.Ordinal) || !type.EndsWith('>'))
            return null;
        return SplitTopLevel(type[(name.Length + 1)..^1]);
    }

    /// <summary>Splits at the commas outside angle brackets and parentheses; empty parts are dropped.</summary>
    private static List<string> SplitTopLevel(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] is '<' or '(')
                depth++;
            if (i < text.Length && text[i] is '>' or ')')
                depth--;
            if (i < text.Length && (text[i] != ',' || depth != 0))
                continue;
            if (!string.IsNullOrWhiteSpace(text[start..i]))
                parts.Add(text[start..i].Trim());
            start = i + 1;
        }
        return parts;
    }

    private static void Declare(Dictionary<string, List<(string File, string Text)>> table, string name, string file, string text)
    {
        if (!table.TryGetValue(name, out var entries))
            table[name] = entries = [];
        entries.Add((file, text));
    }

    /// <summary>The declaration of <paramref name="name"/> in <paramref name="file"/>, else the one all other files agree on.</summary>
    private static (string File, string Text)? Find(Dictionary<string, List<(string File, string Text)>> table, string file, string name)
    {
        if (!table.TryGetValue(name, out var entries))
            return null;
        foreach (var entry in entries)
        {
            if (entry.File == file)
                return entry;
        }
        if (entries.Exists(entry => Whitespace().Replace(entry.Text, "") != Whitespace().Replace(entries[0].Text, "")))
            throw new InvalidOperationException($"{file}: '{name}' is declared differently in {string.Join(", ", entries.Select(entry => entry.File))}");
        return entries[0];
    }

    /// <summary>An array length or attribute value: integer literals, constants, + - * / and parentheses.</summary>
    private int Evaluate(string file, string expression)
    {
        var tokens = TokenPattern().Matches(expression).Select(match => match.Value).ToList();
        var position = 0;
        var value = Sum();
        if (position != tokens.Count)
            throw new InvalidOperationException($"{file}: cannot evaluate '{expression}'");
        return value;

        int Sum()
        {
            var left = Product();
            while (position < tokens.Count && tokens[position] is "+" or "-")
                left = tokens[position++] == "+" ? left + Product() : left - Product();
            return left;
        }

        int Product()
        {
            var left = Atom();
            while (position < tokens.Count && tokens[position] is "*" or "/")
                left = tokens[position++] == "*" ? left * Atom() : left / Atom();
            return left;
        }

        int Atom()
        {
            if (position >= tokens.Count)
                throw new InvalidOperationException($"{file}: cannot evaluate '{expression}'");
            var token = tokens[position++];
            if (token == "(")
            {
                var inner = Sum();
                position++;
                return inner;
            }
            if (char.IsDigit(token[0]))
            {
                var digits = token.TrimEnd('u', 'i');
                return digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? int.Parse(digits[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) : int.Parse(digits, CultureInfo.InvariantCulture);
            }
            var constant = Find(_constants, file, token) ?? throw new InvalidOperationException($"{file}: '{token}' in '{expression}' is not a constant of any shader");
            return Evaluate(constant.File, constant.Text);
        }
    }

    private static int RoundUp(int align, int value) => (value + align - 1) / align * align;

    [GeneratedRegex(@"//[^\n]*")]
    private static partial Regex LineComment();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex BlockComment();

    [GeneratedRegex(@"\bstruct\s+(\w+)\s*\{([^}]*)\}")]
    private static partial Regex StructPattern();

    [GeneratedRegex(@"\bconst\s+(\w+)\s*(?::\s*\w+\s*)?=([^;]+);")]
    private static partial Regex ConstantPattern();

    [GeneratedRegex(@"\balias\s+(\w+)\s*=([^;]+);")]
    private static partial Regex AliasPattern();

    [GeneratedRegex(@"\bvar\s*<\s*(?:uniform|storage)[^>]*>\s*(\w+)\s*:([^;]+);")]
    private static partial Regex BufferPattern();

    [GeneratedRegex(@"^\s*((?:@\w+(?:\([^)]*\))?\s*)*)(\w+)\s*:(.+)$", RegexOptions.Singleline)]
    private static partial Regex MemberPattern();

    [GeneratedRegex(@"@(\w+)\(([^)]*)\)")]
    private static partial Regex AttributePattern();

    [GeneratedRegex(@"^vec([234])(?:([fiuh])|<(\w+)>)$")]
    private static partial Regex VectorPattern();

    [GeneratedRegex(@"^mat([234])x([234])(?:f|<f32>)$")]
    private static partial Regex MatrixPattern();

    [GeneratedRegex(@"0[xX][0-9a-fA-F]+[ui]?|\d+[ui]?|\w+|[-+*/()]")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

/// <summary>The layout the runtime gives a C# struct: sizes and field offsets are measured on real values, not computed from rules.</summary>
internal static class ClrLayout
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static int SizeOf(Type type) => Bytes(Activator.CreateInstance(type)!).Length;

    /// <summary>The fields of <paramref name="type"/> in memory order. The name of a record's property stands for its backing field.</summary>
    public static List<(string Name, Type Type, int Offset, int Size)> Fields(Type type)
    {
        var fields = new List<(string Name, Type Type, int Offset, int Size)>();
        foreach (var field in type.GetFields(Instance))
        {
            // The first byte of a field is never padding, so the first byte that changes when the field is filled is where it starts.
            var holder = Activator.CreateInstance(type)!;
            field.SetValue(holder, Filled(field.FieldType));
            var name = field.Name.StartsWith('<') ? field.Name[1..field.Name.IndexOf('>')] : field.Name;
            fields.Add((name, field.FieldType, Array.IndexOf(Bytes(holder), (byte)0xFF), SizeOf(field.FieldType)));
        }
        fields.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        return fields;
    }

    /// <summary>Kind of a 4-byte enum: a number the shader may read as u32 or as i32.</summary>
    public const string EnumKind = "enum";

    /// <summary>
    /// Adds every primitive of <paramref name="type"/> placed at <paramref name="offset"/>. A ulong is two u32, low word
    /// first (a bit mask the shader reads as two words); any other primitive WGSL has no 4-byte scalar for keeps its C# name as kind.
    /// </summary>
    public static void Flatten(Type type, int offset, string path, List<LayoutScalar> into)
    {
        if (type.IsEnum && SizeOf(type) == 4)
        {
            into.Add(new LayoutScalar(offset, EnumKind, path));
            return;
        }
        if (type == typeof(ulong))
        {
            into.Add(new LayoutScalar(offset, "u32", path + ".low"));
            into.Add(new LayoutScalar(offset + 4, "u32", path + ".high"));
            return;
        }
        if (type.IsPrimitive)
        {
            into.Add(new LayoutScalar(offset, type == typeof(float) ? "f32" : type == typeof(uint) ? "u32" : type == typeof(int) ? "i32" : type.Name, path));
            return;
        }
        if (type.GetCustomAttribute<InlineArrayAttribute>() is { } inline)
        {
            var element = type.GetFields(Instance)[0].FieldType;
            for (var i = 0; i < inline.Length; i++)
                Flatten(element, offset + i * SizeOf(element), $"{path}[{i}]", into);
            return;
        }
        foreach (var field in Fields(type))
            Flatten(field.Type, offset + field.Offset, path.Length == 0 ? field.Name : $"{path}.{field.Name}", into);
    }

    private static byte[] Bytes(object value) => (byte[])typeof(ClrLayout).GetMethod(nameof(BytesOf), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(value.GetType()).Invoke(null, [value])!;

    private static object Filled(Type type) => typeof(ClrLayout).GetMethod(nameof(FilledOf), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(type).Invoke(null, null)!;

    private static byte[] BytesOf<T>(T value) where T : struct => MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)).ToArray();

    private static T FilledOf<T>() where T : struct
    {
        var value = default(T);
        MemoryMarshal.AsBytes(new Span<T>(ref value)).Fill(0xFF);
        return value;
    }
}
