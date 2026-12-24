using System.Globalization;
using System.Numerics;
using System.Text;
using ZEngine.Core;

namespace ZEngine.UI;

/// <summary>A <c>.ui</c> text as a tree of controls, ready to be laid out, used and drawn.</summary>
public sealed class UiScreen
{
    private readonly Dictionary<string, UiControl> _byName = new(StringComparer.Ordinal);

    private UiScreen(string name, UiDocument document)
    {
        Name = name;
        Document = document;
    }

    public string Name { get; }

    public UiDocument Document { get; }

    public UiControl Root { get; private set; } = null!;

    /// <summary>The control that reacts to confirm and left/right; null when the screen has none.</summary>
    public UiControl? Focused { get; internal set; }

    /// <summary>The dropdown whose list is open, and the choice marked in it.</summary>
    internal UiControl? OpenList { get; set; }

    internal int ListIndex { get; set; }

    /// <summary>The slider the mouse is dragging.</summary>
    internal UiControl? Dragged { get; set; }

    /// <summary>0..1 since the screen was opened.</summary>
    internal float Shown { get; set; }

    public UiControl? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>Controls in file order.</summary>
    public IEnumerable<UiControl> Controls => Document.Nodes.Select(node => _byName[node.Name]);

    /// <summary>Builds the controls; throws <see cref="FormatException"/> as <c>path:line: problem</c> on the first value that cannot be read.</summary>
    /// <param name="hasScreen">Whether a screen of that name exists, to check buttons that open one; null skips the check.</param>
    public static UiScreen Load(string name, UiDocument document, UiStyle style, UiSettings settings, Func<string, bool>? hasScreen = null)
    {
        var screen = new UiScreen(name, document);
        foreach (var node in document.Nodes)
            screen._byName.Add(node.Name, new Reader(document, node, style, settings, hasScreen).Read());
        foreach (var node in document.Nodes)
        {
            if (node != document.Root)
                screen._byName[node.Parent].Add(screen._byName[node.Name]);
        }
        screen.Root = screen._byName[document.Root.Name];
        if (document.Focus.Length > 0 && !screen._byName[document.Focus].IsInteractive)
            throw document.Error(document.FocusLine, $"'{document.Focus}' cannot have the focus (only button, slider, toggle and dropdown can)");
        return screen;
    }

    /// <summary>
    /// Where the last layout put every visible control: <c>control.&lt;name&gt;.rect = x y width height</c> in pixels, in file
    /// order. Tests and AI tools check a layout with it instead of looking at a picture.
    /// </summary>
    public string DescribeRects()
    {
        var text = new StringBuilder();
        foreach (var control in Controls)
        {
            if (control.Rect != default)
                text.Append(CultureInfo.InvariantCulture, $"control.{control.Name}.rect = {control.Rect.X} {control.Rect.Y} {control.Rect.Width} {control.Rect.Height}\n");
        }
        return text.ToString();
    }

    /// <summary>The visible control the player can use at <paramref name="point"/>.</summary>
    internal UiControl? InteractiveAt(Vector2 point) => Topmost(Root, point, true);

    /// <summary>The innermost visible control at <paramref name="point"/> (editor).</summary>
    public UiControl? ControlAt(Vector2 point) => Topmost(Root, point, false);

    private static UiControl? Topmost(UiControl control, Vector2 point, bool interactive)
    {
        if (!control.Visible)
            return null;
        for (var i = control.ChildList.Count - 1; i >= 0; i--)
        {
            if (Topmost(control.ChildList[i], point, interactive) is { } hit)
                return hit;
        }
        return control.Clip.Contains(point) && (control.IsInteractive || !interactive) ? control : null;
    }

    /// <summary>Reads the values of one control.</summary>
    private readonly struct Reader(UiDocument document, UiNode node, UiStyle style, UiSettings settings, Func<string, bool>? hasScreen)
    {
        public UiControl Read()
        {
            var setting = Text("setting");
            if (setting.Length > 0)
                CheckSetting(setting);
            var action = (UiAction)Choice("action");
            var options = Text("options").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var control = new UiControl(node.Name, node.Type)
            {
                Width = Size("width"),
                Height = Size("height"),
                MinWidth = Size("min_width"),
                MaxWidth = Size("max_width"),
                MinHeight = Size("min_height"),
                MaxHeight = Size("max_height"),
                Grow = Number("grow", 0f, 1000f),
                Align = (UiAlign)Choice("align"),
                Place = (UiPlace)Choice("anchor"),
                Margin = Insets("margin"),
                Padding = Insets("padding"),
                Gap = Size("gap"),
                Columns = (int)Number("columns", 1f, 100f),
                AlignItems = (UiAlign)(Choice("align_items") + 1),
                Justify = Choice("justify") is var justify && justify == 3 ? UiAlign.Fill : UiAlign.Start + justify,
                Font = Size("font"),
                Strong = Flag("strong"),
                Color = Color("color"),
                TextAlign = UiAlign.Start + Choice("text_align"),
                Wrap = Flag("wrap"),
                Background = Color("background"),
                Border = Color("border"),
                Radius = Size("radius"),
                Shadow = Size("shadow"),
                Image = Text("image"),
                Fit = (UiFit)Choice("fit"),
                Slice = Number("slice", 0f, 4096f),
                Tint = Color("tint"),
                Action = action,
                Target = Target(action),
                Setting = setting,
                Min = Number("min", float.MinValue, float.MaxValue),
                Max = Number("max", float.MinValue, float.MaxValue),
                Step = Number("step", 0f, float.MaxValue),
                Options = options,
                Text = Text("text").Replace("\\n", "\n", StringComparison.Ordinal),
                Visible = Flag("visible"),
                Value = setting.Length > 0 ? settings.Get(setting) : Number("value", float.MinValue, float.MaxValue),
            };
            if (control.Type == UiControlType.Slider && setting.Length == 0 && (control.Max <= control.Min || control.Step <= 0f))
                throw document.Error(LineOf("max"), $"'{node.Name}' needs min below max and a step above 0");
            if (control.Type == UiControlType.Dropdown && setting.Length == 0 && options.Length == 0)
                throw document.Error(node.Line, $"dropdown '{node.Name}' needs options or a setting");
            return control;
        }

        private string Target(UiAction action)
        {
            var target = Text("target");
            if (action != UiAction.Open)
                return target;
            if (target.Length == 0)
                throw document.Error(LineOf("action"), $"'{node.Name}' opens a screen, so it needs a target");
            if (hasScreen != null && !hasScreen(target))
                throw document.Error(LineOf("target"), $"'{node.Name}': there is no screen '{target}'");
            return target;
        }

        private void CheckSetting(string id)
        {
            if (!settings.Has(id))
                throw document.Error(LineOf("setting"), $"unknown setting '{id}' (known: {string.Join(", ", settings.Definitions.Select(known => known.Id))})");
            var kind = settings.Definition(id).Kind;
            var needed = node.Type switch
            {
                UiControlType.Slider => UiSettingKind.Number,
                UiControlType.Toggle => UiSettingKind.Flag,
                _ => UiSettingKind.Choice,
            };
            if (kind != needed)
                throw document.Error(LineOf("setting"), $"a {UiSchema.Word(node.Type)} cannot set '{id}', which is a {kind}");
        }

        private int LineOf(string property) => node.Find(property)?.Line ?? node.Line;

        private string Text(string property) => node.Get(property) ?? UiSchema.Find(property)!.Default;

        private FormatException Error(string property, string problem) => document.Error(LineOf(property), $"'{node.Name}': {property}: {problem}");

        private float Number(string property, float min, float max)
        {
            var text = Text(property);
            if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max && float.IsFinite(value))
                return value;
            throw Error(property, min == float.MinValue ? $"must be a number, got '{text}'" : string.Create(CultureInfo.InvariantCulture, $"must be a number from {min} to {max}, got '{text}'"));
        }

        private bool Flag(string property) => Text(property) switch
        {
            "true" => true,
            "false" => false,
            var text => throw Error(property, $"must be true or false, got '{text}'"),
        };

        private int Choice(string property)
        {
            var choices = UiSchema.Find(property)!.Choices;
            var text = Text(property);
            for (var i = 0; i < choices.Length; i++)
            {
                if (choices[i].Word == text)
                    return i;
            }
            throw Error(property, $"must be one of {string.Join(", ", choices.Select(choice => choice.Word))}, got '{text}'");
        }

        private float Size(string property) => style.TrySize(Text(property), out var size, out var error) ? size : throw Error(property, error);

        private Vector4 Color(string property) => style.TryColor(Text(property), out var color, out var error) ? color : throw Error(property, error);

        private UiInsets Insets(string property)
        {
            var parts = Text(property).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is not (1 or 2 or 4))
                throw Error(property, "must be one, two (vertical horizontal) or four (top right bottom left) sizes");
            Span<float> sizes = stackalloc float[4];
            for (var i = 0; i < parts.Length; i++)
            {
                if (!style.TrySize(parts[i], out sizes[i], out var error))
                    throw Error(property, error);
            }
            return parts.Length switch
            {
                1 => new UiInsets(sizes[0], sizes[0], sizes[0], sizes[0]),
                2 => new UiInsets(sizes[0], sizes[1], sizes[0], sizes[1]),
                _ => new UiInsets(sizes[0], sizes[1], sizes[2], sizes[3]),
            };
        }
    }
}
