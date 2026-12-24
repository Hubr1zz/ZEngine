using System.Globalization;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Tools.Kit;
using ZEngine.UI;

namespace ZEngine.Editor;

/// <summary>
/// The properties of the selected control in the 界面 panel, made from <see cref="UiSchema"/>: only those that do something
/// for this type in this container. Sizes and colors are chosen from the design tokens first, so screens keep one look.
/// </summary>
internal sealed class UiPropertyFields
{
    private const string None = "无";
    private const string Custom = "自定义";
    private const string Separate = "四边分别设";
    private const string Unbound = "不绑定";

    private static readonly string[] _sides = ["　上", "　右", "　下", "　左"];
    private static readonly string[] _sideKeys = ["top", "right", "bottom", "left"];
    private static readonly string[] _groups = ["内容", "行为", "布局", "外观"];
    private static readonly Dictionary<string, string[]> _choiceNames = UiSchema.Properties.Where(property => property.Choices.Length > 0).ToDictionary(property => property.Key, property => property.Choices.Select(choice => choice.Label).ToArray());

    private static readonly Dictionary<string, string[]> _insetIds = UiSchema.Properties.Where(property => property.Kind == UiValueKind.Insets).ToDictionary(property => property.Key, property => _sideKeys.Select(side => $"{property.Key}.{side}").ToArray());
    private static readonly Dictionary<string, (string Rgb, string Alpha)> _colorIds = UiSchema.Properties.Where(property => property.Kind == UiValueKind.Color).ToDictionary(property => property.Key, property => ($"{property.Key}.rgb", $"{property.Key}.alpha"));
    private static readonly Dictionary<string, string> _numberIds = UiSchema.Properties.Select(property => property.Key).Concat(_insetIds.Values.SelectMany(ids => ids)).ToDictionary(id => id, id => id + ".number");

    private readonly Dictionary<string, (string[] Tokens, string[] Names)> _sizes = new(StringComparer.Ordinal);
    private readonly Dictionary<UiControlType, (string[] Ids, string[] Names)> _settings = [];
    private readonly List<UiProperty> _shown = [];
    private readonly HashSet<string> _shownGroups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> _sideValues = new(StringComparer.Ordinal);
    private (string[] Tokens, string[] Names) _colors = ([], []);
    private string[] _screenNames = [];
    private UiStyle? _style;
    private UiFileEdits? _file;
    private int _version = -1;
    private UiNode? _node;
    private bool _isInteractive;

    /// <summary>Draws the fields; a change goes into the file as one undo step.</summary>
    /// <param name="screens">Names a button can open.</param>
    public void Draw(Ui ui, EditorContext editor, UiFileEdits file, UiNode node, UiPreview preview, string[] screens)
    {
        _screenNames = screens;
        Refresh(file, node, preview);
        foreach (var group in _groups)
        {
            if (!_shownGroups.Contains(group))
                continue;
            ui.Space(UiSpace.Xs);
            if (!ui.Group(group, defaultOpen: true))
                continue;
            foreach (var property in _shown)
            {
                if (property.Group != group)
                    continue;
                DrawProperty(ui, editor, property);
                // The change may have removed the control or the property list is out of date.
                if (_file!.Version != _version)
                    return;
            }
            if (group == "行为" && _isInteractive)
                DrawFocus(ui);
        }
    }

    private void Refresh(UiFileEdits file, UiNode node, UiPreview preview)
    {
        if (_style != preview.Screens.Style)
        {
            _style = preview.Screens.Style;
            ReadTokens(_style.Tokens);
        }
        if (_settings.Count == 0)
            ReadSettings(preview.Settings);
        if (_file == file && _version == file.Version && _node == node)
            return;
        (_file, _version, _node) = (file, file.Version, node);
        _isInteractive = node.Type >= UiControlType.Button;
        UiControlType? parent = node == file.Document.Root ? null : file.Document.Find(node.Parent)!.Type;
        _shown.Clear();
        _shownGroups.Clear();
        _sideValues.Clear();
        foreach (var property in UiSchema.Properties)
        {
            if (property.Group.Length == 0 || !property.AppliesTo(node.Type) || !property.AppliesIn(parent) || !IsUsed(node, property.Key))
                continue;
            _shown.Add(property);
            _shownGroups.Add(property.Group);
        }
    }

    // Fields that another field switches off are not shown.
    private static bool IsUsed(UiNode node, string key) => key switch
    {
        "target" => node.Get("action") == "open",
        "value" or "min" or "max" or "step" or "options" => node.Get("setting") == null,
        _ => true,
    };

    private void ReadTokens(DesignTokens tokens)
    {
        _sizes.Clear();
        foreach (var prefix in UiSchema.Properties.Select(property => property.Tokens).Where(prefix => prefix.Length > 0).Distinct())
        {
            var known = tokens.Numbers.Where(token => token.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(token => token.Value).ToArray();
            _sizes[prefix] = ([.. known.Select(token => token.Key)], [None, .. known.Select(token => string.Create(CultureInfo.InvariantCulture, $"{token.Key}　{token.Value}")), Custom, Separate]);
        }
        string[] colors = [.. tokens.Colors.Keys.Order(StringComparer.Ordinal)];
        _colors = (colors, [None, .. colors, Custom]);
    }

    private void ReadSettings(UiSettings settings)
    {
        foreach (var (type, kind) in new[] { (UiControlType.Slider, UiSettingKind.Number), (UiControlType.Toggle, UiSettingKind.Flag), (UiControlType.Dropdown, UiSettingKind.Choice) })
        {
            var fitting = settings.Definitions.Where(setting => setting.Kind == kind).ToArray();
            _settings[type] = ([.. fitting.Select(setting => setting.Id)], [Unbound, .. fitting.Select(setting => setting.Label)]);
        }
    }

    // ---- one property ----------------------------------------------------------------------------------------

    private void DrawProperty(Ui ui, EditorContext editor, UiProperty property)
    {
        var value = _node!.Get(property.Key) ?? property.Default;
        switch (property.Kind)
        {
            case UiValueKind.Flag:
                DrawFlag(ui, property, value);
                break;
            case UiValueKind.Number:
                DrawNumber(ui, property, property.Key, property.Label, value, property.Default, out var number);
                Set(ui, property, number);
                break;
            case UiValueKind.Size:
                DrawSize(ui, property, property.Key, property.Label, value, false, out var size);
                Set(ui, property, size);
                break;
            case UiValueKind.Insets:
                DrawInsets(ui, property, value);
                break;
            case UiValueKind.Color:
                DrawColor(ui, property, value);
                break;
            case UiValueKind.Choice:
                DrawChoice(ui, property, value);
                break;
            case UiValueKind.Setting:
                DrawSetting(ui, property, value);
                break;
            case UiValueKind.Screen:
                DrawScreen(ui, property, value);
                break;
            case UiValueKind.Image:
                DrawImage(ui, editor, property, value);
                break;
            default:
                DrawText(ui, property, value);
                break;
        }
    }

    private static UiField Field(UiProperty property) => new(property.Label) { Id = property.Key, Tooltip = property.Hint };

    private static void Anchor(Ui ui, string key) => ui.Anchor(Names.UiField(key));

    // Null: nothing changed. Methods with a lambda allocate it when they are entered, so every frame stops before them.
    private void Set(Ui ui, UiProperty property, string? value)
    {
        if (value != null)
            SetText(ui, property, value);
    }

    private void SetText(Ui ui, UiProperty property, string value) => Change(ui, property, document => document.Set(_node!.Name, property.Key, value));

    private void Change(Ui ui, UiProperty property, Func<UiDocument, string> change)
    {
        var name = $"{_node!.Name} 的{property.Label}";
        // While the mouse drags a number the file waits; the panel writes it when the widget is let go.
        if (ui.WidgetActive)
            _file!.Preview(name, change);
        else
            _file!.Edit(name, change);
    }

    private void DrawFlag(Ui ui, UiProperty property, string value)
    {
        var on = value == "true";
        var changed = ui.Toggle(Field(property), ref on, property.Default == "true").Changed;
        Anchor(ui, property.Key);
        if (changed)
            Set(ui, property, on ? "true" : "false");
    }

    private void DrawFocus(Ui ui)
    {
        var focused = _file!.Document.Focus == _node!.Name;
        var changed = ui.Toggle(new UiField("打开时先选中") { Tooltip = "界面打开时高亮停在这个控件上；都不选就停在第一个" }, ref focused, false).Changed;
        ui.Anchor("ui.field.focus");
        if (changed)
            SetFocus(focused ? _node.Name : "");
    }

    private void SetFocus(string name) => _file!.Edit(name.Length > 0 ? $"先选中 {name}" : "不指定先选中谁", document => document.SetFocus(name));

    private static void DrawNumber(Ui ui, UiProperty property, string id, string label, string value, string fallback, out string? result)
    {
        result = null;
        var number = Read(value);
        // A whole-number range looks and steps like one.
        var range = property.Key switch
        {
            "grow" or "step" or "min" or "max" or "value" => UiRange.Free(2, 0.02f),
            _ => UiRange.Free(0, 1f),
        };
        if (ui.Number(new UiField(label) { Id = id, Tooltip = property.Hint }, ref number, Read(fallback), range).Changed)
            result = Write(property.Key is "min" or "max" or "value" ? number : MathF.Max(number, property.Key == "columns" ? 1f : 0f), range.Decimals);
        Anchor(ui, id);
    }

    /// <summary>A size: a choice of tokens, and a number below it when none of them is meant. Sizes that rarely are tokens are just the number.</summary>
    /// <param name="separable">Offers <see cref="Separate"/>, reported as that word.</param>
    private void DrawSize(Ui ui, UiProperty property, string id, string label, string value, bool separable, out string? result)
    {
        result = null;
        if (property.Tokens.Length == 0)
        {
            if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                DrawNumber(ui, property, id, label, value, property.Default, out result);
                return;
            }
            // A token someone wrote into the file.
            var text = value;
            if (ui.TextLine(new UiField(label) { Id = id, Tooltip = property.Hint }, ref text, property.Default).Changed)
                result = text;
            Anchor(ui, id);
            return;
        }
        var (tokens, names) = _sizes[property.Tokens];
        var custom = names.Length - 2;
        var options = names.AsSpan(0, separable ? names.Length : names.Length - 1);
        var index = IndexOf(tokens, value, custom);
        var before = index;
        var edit = ui.Choice(new UiField(label) { Id = id, Tooltip = property.Hint }, ref index, options, IndexOf(tokens, property.Default, custom));
        Anchor(ui, id);
        if (edit.Changed && index == custom)
            result = Write(MathF.Max(Resolve(value), 1f), 0);
        else if (edit.Changed)
            result = index > custom ? Separate : index == 0 ? "0" : tokens[index - 1];
        if (result != null || before != custom)
            return;
        var number = Resolve(value);
        if (ui.Number(new UiField("　数值") { Id = _numberIds[id], Tooltip = property.Hint }, ref number, null, UiRange.Free(0, 0.5f)).Changed)
            result = Write(MathF.Max(number, 0f), 0);
    }

    private void DrawInsets(Ui ui, UiProperty property, string value)
    {
        if (!value.Contains(' '))
        {
            DrawSize(ui, property, property.Key, property.Label, value, true, out var all);
            Set(ui, property, all == Separate ? $"{value} {value} {value} {value}" : all);
            return;
        }
        var (_, names) = _sizes[property.Tokens];
        var index = names.Length - 1;
        var changed = ui.Choice(Field(property), ref index, names, 0).Changed;
        Anchor(ui, property.Key);
        if (!_sideValues.TryGetValue(property.Key, out var sides))
        {
            sides = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (sides.Length == 2)
                sides = [sides[0], sides[1], sides[0], sides[1]];
            _sideValues.Add(property.Key, sides);
        }
        if (changed)
        {
            Set(ui, property, index == 0 ? "0" : index == names.Length - 2 ? Write(MathF.Max(Resolve(sides[0]), 1f), 0) : _sizes[property.Tokens].Tokens[index - 1]);
            return;
        }
        for (var side = 0; side < 4; side++)
        {
            DrawSize(ui, property, _insetIds[property.Key][side], _sides[side], sides[side], false, out var one);
            if (one == null)
                continue;
            string[] all = [.. sides];
            all[side] = one;
            Set(ui, property, string.Join(' ', all));
            return;
        }
    }

    private void DrawColor(Ui ui, UiProperty property, string value)
    {
        var (tokens, names) = _colors;
        var custom = names.Length - 1;
        _style!.TryColor(value, out var color, out _);
        var space = value.IndexOf(' ');
        var name = space < 0 ? value.AsSpan() : value.AsSpan(0, space);
        var index = custom;
        if (name.SequenceEqual("none"))
            index = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (name.SequenceEqual(tokens[i]))
                index = i + 1;
        }
        var (before, hasAlpha) = (index, space >= 0);
        var edit = ui.Choice(Field(property), ref index, names, property.Default == "none" ? 0 : Math.Max(Array.IndexOf(names, property.Default), 0));
        Anchor(ui, property.Key);
        if (edit.Changed)
        {
            var alpha = hasAlpha && index > 0 ? value[space..] : "";
            Set(ui, property, (index == 0 ? "none" : index == custom ? Hex(before == 0 ? Vector4.One : color) : tokens[index - 1]) + alpha);
            return;
        }
        if (before == 0)
            return;
        var rgb = new Vector3(color.X, color.Y, color.Z);
        if (before == custom && ui.Color(new UiField("　颜色") { Id = _colorIds[property.Key].Rgb }, ref rgb).Changed)
        {
            rgb = Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);
            Set(ui, property, Hex(new Vector4(rgb, 1f)) + (hasAlpha ? value[space..] : ""));
            return;
        }
        var opacity = color.W;
        if (ui.Number(new UiField("　不透明度") { Id = _colorIds[property.Key].Alpha }, ref opacity, 1f, new UiRange(0f, 1f)).Changed)
            Set(ui, property, opacity >= 1f ? name.ToString() : $"{name} {Write(Math.Clamp(opacity, 0f, 1f), 2)}");
    }

    private void DrawChoice(Ui ui, UiProperty property, string value)
    {
        var index = IndexOf(property.Choices, value);
        var edit = ui.Choice(Field(property), ref index, _choiceNames[property.Key], IndexOf(property.Choices, property.Default));
        Anchor(ui, property.Key);
        if (!edit.Changed)
            return;
        if (property.Key == "action")
            SetAction(ui, property, property.Choices[index].Word);
        else
            Set(ui, property, property.Choices[index].Word);
    }

    // "Open another screen" needs one to open, so both lines are written together, and both go together.
    private void SetAction(Ui ui, UiProperty property, string word)
    {
        var name = _node!.Name;
        if (word != "open")
        {
            Change(ui, property, document => UiDocument.Parse(document.Path, document.Set(name, "action", word)).Set(name, "target", null));
            return;
        }
        var target = _screenNames.FirstOrDefault(screen => screen != _file!.File.Name);
        if (target != null)
            Change(ui, property, document => UiDocument.Parse(document.Path, document.Set(name, "action", word)).Set(name, "target", target));
    }

    private void DrawScreen(Ui ui, UiProperty property, string value)
    {
        var index = Array.IndexOf(_screenNames, value);
        var changed = ui.Choice(Field(property), ref index, _screenNames).Changed;
        Anchor(ui, property.Key);
        if (changed)
            Set(ui, property, _screenNames[index]);
    }

    private void DrawSetting(Ui ui, UiProperty property, string value)
    {
        var (ids, names) = _settings[_node!.Type];
        var index = Array.IndexOf(ids, value) + 1;
        var changed = ui.Choice(Field(property), ref index, names, 0).Changed;
        Anchor(ui, property.Key);
        if (changed)
            Bind(ui, property, index == 0 ? "" : ids[index - 1]);
    }

    private void Bind(Ui ui, UiProperty property, string id)
    {
        var name = _node!.Name;
        // A dropdown without a setting cannot be without options.
        if (id.Length == 0 && _node.Type == UiControlType.Dropdown && _node.Get("options") == null)
            Change(ui, property, document => UiDocument.Parse(document.Path, document.Set(name, "options", UiTemplates.Options)).Set(name, property.Key, null));
        else
            Set(ui, property, id);
    }

    private void DrawImage(Ui ui, EditorContext editor, UiProperty property, string value)
    {
        var reference = value.Length == 0 ? null : value;
        var changed = ui.Asset(Field(property), ref reference, ".png .jpg .jpeg", editor.Assets).Changed;
        Anchor(ui, property.Key);
        if (changed)
            Set(ui, property, reference ?? "");
    }

    private void DrawText(Ui ui, UiProperty property, string value)
    {
        var text = value;
        var changed = ui.TextLine(Field(property), ref text, property.Default).Changed;
        Anchor(ui, property.Key);
        if (changed)
            Set(ui, property, text.Trim());
    }

    // ---- values ----------------------------------------------------------------------------------------------

    private static int IndexOf(string[] tokens, string value, int custom)
    {
        var token = Array.IndexOf(tokens, value);
        if (token >= 0)
            return token + 1;
        return value == "0" ? 0 : custom;
    }

    private static int IndexOf((string Word, string Label)[] choices, string word)
    {
        for (var i = 0; i < choices.Length; i++)
        {
            if (choices[i].Word == word)
                return i;
        }
        return -1;
    }

    private float Resolve(string value) => _style!.TrySize(value, out var size, out _) ? size : 0f;

    private static float Read(string value) => float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0f;

    private static string Write(float value, int decimals) => MathF.Round(value, decimals).ToString("0.###", CultureInfo.InvariantCulture);

    private static string Hex(Vector4 color) => $"{Byte(color.X):x2}{Byte(color.Y):x2}{Byte(color.Z):x2}";

    private static int Byte(float value) => (int)MathF.Round(value * 255f);
}
