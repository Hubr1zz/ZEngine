using System.Globalization;
using System.Numerics;
using ZEngine.Core;

namespace ZEngine.UI;

/// <summary>
/// Look of the game's UI: the engine's design tokens (<see cref="DesignTokens"/>), then <c>game.style</c> texts that add or
/// replace tokens, name the fonts and style the built-in controls. Every size is in points. Read with
/// <see cref="Parse"/>; a later text only has to write what it changes.
/// </summary>
public sealed class UiStyle
{
    public const string FileName = "game.style";

    private const string FontPrefix = "font.family.";

    private readonly DesignTokens _tokens = DesignTokens.CreateDefault();
    private readonly Dictionary<string, (string Value, string Where)> _parts = new(StringComparer.Ordinal);

    private UiStyle()
    {
    }

    /// <summary>Tokens a <c>.ui</c> file can name.</summary>
    public DesignTokens Tokens => _tokens;

    /// <summary>Fonts of normal text: installed names or font files, the first that has a character wins.</summary>
    public IReadOnlyList<string> BodyFonts { get; private set; } = [];

    /// <summary>Fonts of bold text.</summary>
    public IReadOnlyList<string> StrongFonts { get; private set; } = [];

    internal Vector4 FocusColor { get; private set; }

    internal float FocusWidth { get; private set; }

    internal float FocusSeconds { get; private set; }

    internal float ButtonHeight { get; private set; }

    internal float ButtonPadding { get; private set; }

    internal float ButtonRadius { get; private set; }

    internal Vector4 ButtonBackground { get; private set; }

    internal Vector4 ButtonBackgroundFocus { get; private set; }

    internal Vector4 ButtonText { get; private set; }

    internal Vector4 ButtonTextFocus { get; private set; }

    internal float RowHeight { get; private set; }

    internal float RowPadding { get; private set; }

    internal float RowRadius { get; private set; }

    internal float ControlWidth { get; private set; }

    internal float ValueWidth { get; private set; }

    internal Vector4 RowBackgroundFocus { get; private set; }

    internal Vector4 RowText { get; private set; }

    internal Vector4 RowValue { get; private set; }

    internal Vector4 Track { get; private set; }

    internal Vector4 Fill { get; private set; }

    internal Vector4 Knob { get; private set; }

    internal float SliderThickness { get; private set; }

    internal float SliderKnobSize { get; private set; }

    internal float ToggleWidth { get; private set; }

    internal float ToggleHeight { get; private set; }

    internal Vector4 DropdownBackground { get; private set; }

    internal Vector4 DropdownBorder { get; private set; }

    internal float DropdownHeight { get; private set; }

    internal Vector4 ListBackground { get; private set; }

    internal Vector4 ListFocus { get; private set; }

    internal float ScrollbarWidth { get; private set; }

    internal Vector4 ScrollbarColor { get; private set; }

    internal Vector4 NoticeBackground { get; private set; }

    internal Vector4 NoticeText { get; private set; }

    internal Vector4 NoticeMark { get; private set; }

    internal float NoticeSeconds { get; private set; }

    /// <summary>The style compiled into the assembly.</summary>
    public static UiStyle CreateDefault() => Parse([(FileName, UiResources.Read(FileName))]);

    /// <summary>Reads style texts in order, later ones winning; the first has to be complete. Throws <see cref="FormatException"/> as <c>path:line: problem</c>.</summary>
    public static UiStyle Parse(IReadOnlyList<(string Path, string Text)> texts)
    {
        var style = new UiStyle();
        foreach (var (path, text) in texts)
            style.Read(path, text);
        style.Resolve();
        return style;
    }

    /// <summary>Reads a color as written in <c>.ui</c> and <c>.style</c> texts: a token or <c>rrggbb</c>, then an optional opacity; <c>none</c> is transparent.</summary>
    public bool TryColor(string value, out Vector4 color, out string error)
    {
        color = default;
        error = "";
        if (value == "none")
            return true;
        var space = value.IndexOf(' ');
        var name = space < 0 ? value : value[..space];
        if (!_tokens.Colors.TryGetValue(name, out color) && !DesignTokens.TryParseColor(name, out color))
        {
            error = $"'{name}' is neither a color token nor rrggbb nor none";
            return false;
        }
        if (space < 0)
            return true;
        if (!float.TryParse(value.AsSpan(space + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var opacity) || opacity is not (>= 0f and <= 1f))
        {
            error = $"the opacity '{value[(space + 1)..]}' must be a number from 0 to 1";
            return false;
        }
        color.W = opacity;
        return true;
    }

    /// <summary>Reads a size in points: a number of at least 0, or a token.</summary>
    public bool TrySize(string value, out float size, out string error)
    {
        error = "";
        if (_tokens.Numbers.TryGetValue(value, out size))
            return true;
        if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out size) && size >= 0f && float.IsFinite(size))
            return true;
        error = $"'{value}' is neither a number of at least 0 nor a size token";
        return false;
    }

    // Parts of the built-in controls; every other key is a token.
    private static bool IsPart(string key) => key.Split('.')[0] is "button" or "row" or "slider" or "toggle" or "dropdown" or "scrollbar" or "notice" || key == "focus.color" || key.StartsWith(FontPrefix, StringComparison.Ordinal);

    private void Read(string path, string text)
    {
        if (!ParamFile.TryParse(text, out var file, out var error))
            throw new FormatException($"{path}:{error["line ".Length..]}");
        foreach (var key in file.Keys.OrderBy(file.LineOf))
        {
            file.TryGetString(key, out var value);
            var where = $"{path}:{file.LineOf(key)}";
            if (IsPart(key))
            {
                _parts[key] = (value, where);
                continue;
            }
            if (!_tokens.TrySet(key, value, out error))
                throw new FormatException($"{where}: {error}");
        }
    }

    private void Resolve()
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        BodyFonts = Fonts("font.family.body");
        StrongFonts = Fonts("font.family.strong");
        FocusColor = Color("focus.color");
        FocusWidth = _tokens.Numbers["focus.width"];
        FocusSeconds = _tokens.Numbers["motion.focus"];
        ButtonHeight = Size("button.height");
        ButtonPadding = Size("button.padding");
        ButtonRadius = Size("button.radius");
        ButtonBackground = Color("button.background");
        ButtonBackgroundFocus = Color("button.background_focus");
        ButtonText = Color("button.text");
        ButtonTextFocus = Color("button.text_focus");
        RowHeight = Size("row.height");
        RowPadding = Size("row.padding");
        RowRadius = Size("row.radius");
        ControlWidth = Size("row.control_width");
        ValueWidth = Size("row.value_width");
        RowBackgroundFocus = Color("row.background_focus");
        RowText = Color("row.text");
        RowValue = Color("row.value");
        Track = Color("slider.track");
        Fill = Color("slider.fill");
        Knob = Color("slider.knob");
        SliderThickness = Size("slider.thickness");
        SliderKnobSize = Size("slider.knob_size");
        ToggleWidth = Size("toggle.width");
        ToggleHeight = Size("toggle.height");
        DropdownBackground = Color("dropdown.background");
        DropdownBorder = Color("dropdown.border");
        DropdownHeight = Size("dropdown.height");
        ListBackground = Color("dropdown.list");
        ListFocus = Color("dropdown.list_focus");
        ScrollbarWidth = Size("scrollbar.width");
        ScrollbarColor = Color("scrollbar.color");
        NoticeBackground = Color("notice.background");
        NoticeText = Color("notice.text");
        NoticeMark = Color("notice.mark");
        NoticeSeconds = Size("notice.seconds");
        foreach (var (key, part) in _parts)
        {
            if (!used.Contains(key))
                throw new FormatException($"{part.Where}: unknown key '{key}'");
        }

        (string Value, string Where) Part(string key)
        {
            used.Add(key);
            return _parts.TryGetValue(key, out var part) ? part : throw new FormatException($"{FileName}: missing key '{key}'");
        }

        Vector4 Color(string key)
        {
            var (value, where) = Part(key);
            return TryColor(value, out var color, out var error) ? color : throw new FormatException($"{where}: {key}: {error}");
        }

        float Size(string key)
        {
            var (value, where) = Part(key);
            return TrySize(value, out var size, out var error) ? size : throw new FormatException($"{where}: {key}: {error}");
        }

        string[] Fonts(string key) => Part(key).Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
