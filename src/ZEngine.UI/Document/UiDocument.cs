using System.Text;
using ZEngine.Core;

namespace ZEngine.UI;

/// <summary>One control as written in the file. <paramref name="Line"/> is its first line (1-based).</summary>
public sealed record UiNode(string Name, int Line, IReadOnlyList<ParamEntry> Entries)
{
    public UiControlType Type { get; internal init; }

    /// <summary>Name of the container; empty for the root.</summary>
    public string Parent { get; internal init; } = "";

    /// <summary>The written value of a property; null when the control does not set it.</summary>
    public string? Get(string property) => Find(property)?.Value;

    internal ParamEntry? Find(string property)
    {
        // Asked every frame by the editor, so no enumerator.
        for (var i = 0; i < Entries.Count; i++)
        {
            if (Entries[i].Key.AsSpan(UiDocument.ControlPrefix.Length + Name.Length + 1).SequenceEqual(property))
                return Entries[i];
        }
        return null;
    }
}

/// <summary>
/// A <c>.ui</c> text (<c>docs/界面格式.md</c>): <c>control.&lt;name&gt;.&lt;property&gt; = value</c>, one property per line. Children
/// stand in the order in which their names first appear. Edits return the new text and touch only the lines they change.
/// </summary>
public sealed class UiDocument
{
    public const string Extension = ".ui";
    internal const string ControlPrefix = "control.";
    private const string FocusKey = "screen.focus";

    private readonly string[] _lines;
    private readonly List<UiNode> _nodes = [];
    private readonly Dictionary<string, UiNode> _byName = new(StringComparer.Ordinal);

    private UiDocument(string path, string text)
    {
        Path = path;
        Text = text;
        _lines = text.Split('\n');
    }

    /// <summary>Name used in error messages.</summary>
    public string Path { get; }

    public string Text { get; }

    /// <summary>Controls in file order.</summary>
    public IReadOnlyList<UiNode> Nodes => _nodes;

    public UiNode Root { get; private set; } = null!;

    /// <summary>Name of the control that has the focus when the screen opens; empty for the first one.</summary>
    public string Focus { get; private set; } = "";

    internal int FocusLine { get; private set; }

    public UiNode? Find(string name) => _byName.GetValueOrDefault(name);

    public IEnumerable<UiNode> ChildrenOf(string name) => _nodes.Where(node => node.Parent == name && node != Root);

    /// <summary>Reads the structure: names, types, parents, known properties. Throws <see cref="FormatException"/> as <c>path:line: problem</c>. Values are read by <see cref="UiScreen"/>.</summary>
    public static UiDocument Parse(string path, string text)
    {
        var document = new UiDocument(path, text);
        if (!ParamDocument.TryParse(text, out var entries, out var error))
            throw new FormatException($"{path}:{error["line ".Length..]}");
        var order = new List<(string Name, List<ParamEntry> Entries)>();
        var byName = new Dictionary<string, List<ParamEntry>>(StringComparer.Ordinal);
        foreach (var entry in entries.Entries)
        {
            if (entry.Key == FocusKey)
            {
                document.Focus = document.ReadReference(entry);
                document.FocusLine = entry.Line;
                continue;
            }
            var (name, property) = document.SplitKey(entry);
            if (UiSchema.Find(property) == null)
                throw document.Error(entry.Line, $"unknown property '{property}' of '{name}' (known: {string.Join(", ", UiSchema.Properties.Select(known => known.Key))})");
            if (!byName.TryGetValue(name, out var list))
            {
                byName.Add(name, list = []);
                order.Add((name, list));
            }
            list.Add(entry);
        }
        foreach (var (name, list) in order)
            document.Add(name, list);
        document.CheckTree();
        return document;
    }

    /// <summary>Whether <paramref name="name"/> can name a control: lower-case letters, digits and <c>_</c>, starting with a letter.</summary>
    public static bool IsValidName(string name) => name.Length > 0 && name[0] is >= 'a' and <= 'z' && name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');

    /// <summary><paramref name="stem"/>, or with a number behind it when a control has that name.</summary>
    public string FreeName(string stem)
    {
        var name = stem;
        for (var number = 2; _byName.ContainsKey(name); number++)
            name = $"{stem}_{number}";
        return name;
    }

    internal FormatException Error(int line, string problem) => new($"{Path}:{line}: {problem}");

    // ---- edits: each returns the new text ----------------------------------------------------------------

    /// <summary>Sets a property; null or its default value removes the line.</summary>
    public string Set(string name, string property, string? value)
    {
        var node = Need(name);
        var written = node.Find(property);
        if (value == null || value.Length == 0 || value == UiSchema.Find(property)!.Default)
        {
            if (written == null)
                return Text;
            return Join(_lines.Where((_, i) => i != written.Value.Line - 1));
        }
        var key = Key(name, property);
        if (written is { } entry)
        {
            var document = ParamDocument.Parse(Text);
            document.Set(key, value, entry.Tuned);
            return document.Text;
        }
        if (!ParamDocument.IsValidValue(value))
            throw new ArgumentException($"invalid value '{value}' for '{key}'", nameof(value));
        return Insert(node.Entries[^1].Line, $"{key} = {value}");
    }

    /// <summary>Adds a control as the last child of <paramref name="parent"/>, or right after the child <paramref name="after"/>.</summary>
    public string AddControl(string name, UiControlType type, string parent, string? after, params ReadOnlySpan<(string Property, string Value)> properties)
    {
        if (!IsValidName(name) || _byName.ContainsKey(name))
            throw new ArgumentException($"'{name}' is not a free control name", nameof(name));
        var lines = new List<string> { "", $"{Key(name, "type")} = {UiSchema.Word(type)}", $"{Key(name, "parent")} = {ControlPrefix}{parent}" };
        foreach (var (property, value) in properties)
            lines.Add($"{Key(name, property)} = {value}");
        var before = after ?? ChildrenOf(parent).LastOrDefault()?.Name ?? parent;
        return Insert(BlockEnd(Need(before)), [.. lines]);
    }

    /// <summary>Copies a control with everything in it, right behind it; <paramref name="copy"/> is the name of the copy.</summary>
    public string Duplicate(string name, out string copy)
    {
        var original = Need(name);
        if (original == Root)
            throw new ArgumentException("the outermost control cannot be copied", nameof(name));
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var document = this;
        copy = FreeName(name);
        // Breadth first, so that a copy's parent exists before it.
        var waiting = new Queue<UiNode>([original]);
        while (waiting.TryDequeue(out var node))
        {
            var target = document.FreeName(node.Name);
            names.Add(node.Name, target);
            var parent = node == original ? node.Parent : names[node.Parent];
            var properties = node.Entries.Where(entry => !entry.Key.EndsWith(".type", StringComparison.Ordinal) && !entry.Key.EndsWith(".parent", StringComparison.Ordinal)).Select(entry => (entry.Key[(entry.Key.LastIndexOf('.') + 1)..], entry.Value));
            document = Parse(Path, document.AddControl(target, node.Type, parent, node == original ? name : null, [.. properties]));
            foreach (var child in ChildrenOf(node.Name))
                waiting.Enqueue(child);
        }
        return document.Text;
    }

    /// <summary>Chooses the control that is marked when the screen opens; empty for the first one.</summary>
    public string SetFocus(string name)
    {
        if (Focus.Length > 0 && name.Length > 0)
            return Join(_lines.Select((line, i) => i == FocusLine - 1 ? Replace(line, ControlPrefix + Focus, ControlPrefix + Need(name).Name) : line));
        if (Focus.Length > 0)
            return Join(_lines.Where((_, i) => i != FocusLine - 1));
        return name.Length == 0 ? Text : Insert(Root.Entries[^1].Line, $"{FocusKey} = {ControlPrefix}{Need(name).Name}");
    }

    /// <summary>Removes a control with everything in it, and the comments directly above.</summary>
    public string Remove(string name)
    {
        if (name == Root.Name)
            throw new ArgumentException("the outermost control cannot be removed", nameof(name));
        var removed = new HashSet<int>();
        RemoveLines(Need(name), removed);
        if (Focus.Length > 0 && (Focus == name || IsInside(Focus, name)))
            removed.Add(FocusLine);
        return Join(_lines.Where((_, i) => !removed.Contains(i + 1)));
    }

    /// <summary>Puts a control into <paramref name="parent"/>, before its child <paramref name="before"/> or last.</summary>
    public string Move(string name, string parent, string? before)
    {
        var node = Need(name);
        if (name == Root.Name || name == parent || IsInside(parent, name))
            throw new ArgumentException($"'{name}' cannot be put into '{parent}'", nameof(parent));
        if (before == name)
            return Text;
        var own = new HashSet<int>();
        OwnLines(node, own);
        var block = own.Order().Select(line => _lines[line - 1]).ToList();
        for (var i = 0; i < block.Count; i++)
        {
            if (block[i].TrimStart().StartsWith(Key(name, "parent"), StringComparison.Ordinal) && node.Find("parent") is { } entry && _lines[entry.Line - 1] == block[i])
                block[i] = block[i].Replace(ControlPrefix + node.Parent, ControlPrefix + parent, StringComparison.Ordinal);
        }
        // Only the order among the children of one container counts, so moving the control's own lines is enough.
        var siblings = ChildrenOf(parent).Where(child => child.Name != name).ToList();
        var target = before != null ? BlockStart(Need(before)) - 1 : siblings.Count > 0 ? BlockEnd(siblings[^1]) : BlockEnd(Need(parent));
        var result = new List<string>();
        for (var line = 0; line <= _lines.Length; line++)
        {
            if (line > 0 && !own.Contains(line))
                result.Add(_lines[line - 1]);
            if (line != target)
                continue;
            if (before == null && result.Count > 0 && result[^1].Trim().Length > 0)
                result.Add(Ending);
            result.AddRange(block);
            if (before != null)
                result.Add(Ending);
        }
        return Join(Collapse(result));
    }

    /// <summary>Renames a control and what refers to it.</summary>
    public string Rename(string name, string newName)
    {
        if (!IsValidName(newName) || _byName.ContainsKey(newName))
            throw new ArgumentException($"'{newName}' is not a free control name", nameof(newName));
        var node = Need(name);
        var lines = (string[])_lines.Clone();
        foreach (var entry in node.Entries)
            lines[entry.Line - 1] = Replace(lines[entry.Line - 1], $"{ControlPrefix}{name}.", $"{ControlPrefix}{newName}.");
        foreach (var child in ChildrenOf(name))
        {
            var line = child.Find("parent")!.Value.Line - 1;
            var equals = lines[line].IndexOf('=');
            lines[line] = lines[line][..equals] + Replace(lines[line][equals..], ControlPrefix + name, ControlPrefix + newName);
        }
        if (Focus == name)
            lines[FocusLine - 1] = Replace(lines[FocusLine - 1], ControlPrefix + name, ControlPrefix + newName);
        return Join(lines);
    }

    /// <summary>Whether <paramref name="name"/> is somewhere below <paramref name="ancestor"/>.</summary>
    public bool IsInside(string name, string ancestor)
    {
        for (var node = Find(name); node != null && node != Root; node = Find(node.Parent))
        {
            if (node.Parent == ancestor)
                return true;
        }
        return false;
    }

    private static string Replace(string line, string old, string with)
    {
        var at = line.IndexOf(old, StringComparison.Ordinal);
        return string.Concat(line.AsSpan(0, at), with, line.AsSpan(at + old.Length));
    }

    private static string Key(string name, string property) => $"{ControlPrefix}{name}.{property}";

    private UiNode Need(string name) => Find(name) ?? throw new KeyNotFoundException($"no control '{name}' in {Path}");

    /// <summary>What stands before the line break: files with CRLF keep it on new lines.</summary>
    private string Ending => _lines[0].EndsWith('\r') ? "\r" : "";

    private static string Join(IEnumerable<string> lines) => string.Join('\n', lines);

    private string Insert(int afterLine, params ReadOnlySpan<string> added)
    {
        var result = new List<string>(_lines);
        // The last line of a file without a final line break gets one.
        if (afterLine == result.Count && Ending.Length > 0 && !result[^1].EndsWith('\r'))
            result[^1] += Ending;
        for (var i = 0; i < added.Length; i++)
            result.Insert(afterLine + i, added[i] + Ending);
        return Join(result);
    }

    // Two blank lines in a row (left where a block was cut out) become one.
    private static List<string> Collapse(List<string> lines)
    {
        for (var i = lines.Count - 2; i > 0; i--)
        {
            if (lines[i].Trim().Length == 0 && lines[i - 1].Trim().Length == 0)
                lines.RemoveAt(i);
        }
        return lines;
    }

    private int BlockStart(UiNode node)
    {
        var line = node.Line;
        while (line > 1 && IsComment(_lines[line - 2]) && !IsFileHead(line - 1))
            line--;
        return line;
    }

    private static bool IsComment(string line) => line.AsSpan().TrimStart().StartsWith("#");

    // A comment block that starts the file describes the file, not the first control.
    private bool IsFileHead(int line)
    {
        for (var i = line; i >= 1; i--)
        {
            if (!IsComment(_lines[i - 1]))
                return false;
        }
        return true;
    }

    /// <summary>Last line of a control and everything in it.</summary>
    private int BlockEnd(UiNode node) => ChildrenOf(node.Name).Select(BlockEnd).Append(node.Entries[^1].Line).Max();

    private void OwnLines(UiNode node, HashSet<int> lines)
    {
        for (var line = BlockStart(node); line < node.Line; line++)
            lines.Add(line);
        foreach (var entry in node.Entries)
            lines.Add(entry.Line);
    }

    private void RemoveLines(UiNode node, HashSet<int> lines)
    {
        OwnLines(node, lines);
        // The blank line in front goes too, so that none pile up.
        var above = BlockStart(node) - 1;
        if (above >= 1 && _lines[above - 1].Trim().Length == 0)
            lines.Add(above);
        foreach (var child in ChildrenOf(node.Name))
            RemoveLines(child, lines);
    }

    // ---- reading -----------------------------------------------------------------------------------------

    private (string Name, string Property) SplitKey(ParamEntry entry)
    {
        var parts = entry.Key.Split('.');
        if (parts.Length != 3 || parts[0] + "." != ControlPrefix)
            throw Error(entry.Line, $"unknown key '{entry.Key}': expected control.<name>.<property> or {FocusKey}");
        if (!IsValidName(parts[1]))
            throw Error(entry.Line, $"'{parts[1]}' is not a control name (lower-case letters, digits and _, starting with a letter)");
        return (parts[1], parts[2]);
    }

    private string ReadReference(ParamEntry entry)
    {
        if (!entry.Value.StartsWith(ControlPrefix, StringComparison.Ordinal))
            throw Error(entry.Line, $"'{entry.Key}' must name a control, such as {ControlPrefix}menu, got '{entry.Value}'");
        return entry.Value[ControlPrefix.Length..];
    }

    private void Add(string name, List<ParamEntry> entries)
    {
        var node = new UiNode(name, entries[0].Line, entries);
        if (node.Find("type") is not { } type)
            throw Error(node.Line, $"'{name}' has no type");
        if (!UiSchema.TryParseType(type.Value, out var parsed))
            throw Error(type.Line, $"unknown type '{type.Value}' (known: {string.Join(", ", UiSchema.Types.Select(known => known.Word))})");
        var parent = node.Find("parent") is { } reference ? ReadReference(reference) : "";
        foreach (var entry in entries)
        {
            var property = UiSchema.Find(entry.Key[(entry.Key.LastIndexOf('.') + 1)..])!;
            if (!property.AppliesTo(parsed))
                throw Error(entry.Line, $"a {type.Value} has no '{property.Key}'");
        }
        node = node with { Type = parsed, Parent = parent };
        _nodes.Add(node);
        _byName.Add(name, node);
    }

    private void CheckTree()
    {
        foreach (var node in _nodes)
        {
            if (node.Parent.Length == 0)
            {
                if (Root != null)
                    throw Error(node.Line, $"'{node.Name}' has no parent, but '{Root.Name}' already is the outermost control");
                Root = node;
                continue;
            }
            var line = node.Find("parent")!.Value.Line;
            if (Find(node.Parent) is not { } parent)
                throw Error(line, $"'{node.Name}': there is no control '{node.Parent}'");
            if (!UiSchema.IsContainer(parent.Type))
                throw Error(line, $"'{node.Name}': '{parent.Name}' is a {UiSchema.Word(parent.Type)} and cannot contain controls");
        }
        if (Root == null)
            throw Error(_nodes.Count > 0 ? _nodes[0].Line : 1, _nodes.Count > 0 ? "every control has a parent, so none is the outermost" : "no controls");
        foreach (var node in _nodes)
        {
            var steps = 0;
            for (var at = node; at != Root; at = _byName[at.Parent])
            {
                if (++steps > _nodes.Count)
                    throw Error(node.Find("parent")!.Value.Line, $"'{node.Name}' is inside itself");
            }
        }
        if (Focus.Length > 0 && Find(Focus) == null)
            throw Error(FocusLine, $"{FocusKey}: there is no control '{Focus}'");
    }
}
