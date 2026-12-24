using System.Globalization;
using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Tools.Kit;

/// <summary>
/// Design tokens of the editor UI, read from <c>src/ZEngine.Core/Theme/editor.theme</c> (<c>引擎内表现设计.md</c> 第 23 条):
/// colors, spacing, font sizes, radii, borders, opacities and motion times. Sizes are points (pixels at 100 %). The text uses
/// the <see cref="ParamFile"/> syntax with colors as <c>rrggbb</c>; every key must be present and no other key is
/// allowed, so the file always shows everything that can be changed. Does not know ImGui (<see cref="ThemeStyle"/> maps it).
/// </summary>
public sealed class UiTheme
{
    /// <summary>Lowest contrast (WCAG) of text on any of the three surfaces.</summary>
    public const float MinTextContrast = 4.5f;

    private UiTheme()
    {
    }

    /// <summary>The theme compiled into the assembly, used until (or without) a theme file.</summary>
    public static UiTheme Default { get; } = LoadDefault();

    /// <summary>Inset areas: input fields, slider tracks.</summary>
    public Vector4 Sunken { get; private init; }

    /// <summary>Panel background.</summary>
    public Vector4 Window { get; private init; }

    /// <summary>Title bars, buttons, popups.</summary>
    public Vector4 Raised { get; private init; }

    public Vector4 Border { get; private init; }

    public Vector4 TextPrimary { get; private init; }

    public Vector4 TextSecondary { get; private init; }

    public Vector4 TextMuted { get; private init; }

    /// <summary>The single accent: selection, focus, primary action, links, slider fill.</summary>
    public Vector4 Accent { get; private init; }

    public Vector4 Success { get; private init; }

    /// <summary>Needs attention, unsaved edits included.</summary>
    public Vector4 Warning { get; private init; }

    public Vector4 Error { get; private init; }

    /// <summary>Set or confirmed by a human (<c>@tuned</c>).</summary>
    public Vector4 Tuned { get; private init; }

    /// <summary>A human-tuned value the AI has changed since.</summary>
    public Vector4 AiChanged { get; private init; }

    public Vector4 AxisX { get; private init; }

    public Vector4 AxisY { get; private init; }

    public Vector4 AxisZ { get; private init; }

    public Vector4 DataWater { get; private init; }

    public Vector4 DataPuddle { get; private init; }

    /// <summary>Lights in the viewport.</summary>
    public Vector4 DataLight { get; private init; }

    /// <summary>混响区.</summary>
    public Vector4 DataReverb { get; private init; }

    /// <summary>回声区.</summary>
    public Vector4 DataEcho { get; private init; }

    public float SpaceXs { get; private init; }

    public float SpaceSm { get; private init; }

    public float SpaceMd { get; private init; }

    public float SpaceLg { get; private init; }

    public float SpaceXl { get; private init; }

    public float FontSmall { get; private init; }

    public float FontBody { get; private init; }

    public float FontTitle { get; private init; }

    public float RadiusControl { get; private init; }

    public float RadiusWindow { get; private init; }

    public float BorderWidth { get; private init; }

    public float FocusWidth { get; private init; }

    public float DisabledOpacity { get; private init; }

    /// <summary>Background opacity of the toolbar and toasts, which float over the picture.</summary>
    public float OverlayOpacity { get; private init; }

    /// <summary>Seconds of the hover and press transitions; 0 switches them off.</summary>
    public float HoverSeconds { get; private init; }

    /// <summary>Seconds a success notice stays before it fades.</summary>
    public float NoticeHoldSeconds { get; private init; }

    public float NoticeFadeSeconds { get; private init; }

    /// <summary>All colors with their keys, in file order (gallery).</summary>
    public IReadOnlyList<UiThemeColor> Colors { get; private init; } = [];

    /// <summary>Parses a theme text; on failure <paramref name="error"/> names the line or the keys.</summary>
    public static bool TryParse(string text, out UiTheme theme, out string error)
    {
        theme = Default;
        if (!ParamFile.TryParse(text, out var file, out error))
            return false;
        var reader = new Reader(file);
        var parsed = new UiTheme
        {
            Colors = reader.Colors,
            Sunken = reader.Color("color.surface.sunken"),
            Window = reader.Color("color.surface.window"),
            Raised = reader.Color("color.surface.raised"),
            Border = reader.Color("color.border"),
            TextPrimary = reader.Color("color.text.primary"),
            TextSecondary = reader.Color("color.text.secondary"),
            TextMuted = reader.Color("color.text.muted"),
            Accent = reader.Color("color.accent"),
            Success = reader.Color("color.success"),
            Warning = reader.Color("color.warning"),
            Error = reader.Color("color.error"),
            Tuned = reader.Color("color.tuned"),
            AiChanged = reader.Color("color.ai"),
            AxisX = reader.Color("color.axis.x"),
            AxisY = reader.Color("color.axis.y"),
            AxisZ = reader.Color("color.axis.z"),
            DataWater = reader.Color("color.data.water"),
            DataPuddle = reader.Color("color.data.puddle"),
            DataLight = reader.Color("color.data.light"),
            DataReverb = reader.Color("color.data.reverb"),
            DataEcho = reader.Color("color.data.echo"),
            SpaceXs = reader.Number("space.xs", 0f, 64f),
            SpaceSm = reader.Number("space.sm", 0f, 64f),
            SpaceMd = reader.Number("space.md", 0f, 64f),
            SpaceLg = reader.Number("space.lg", 0f, 64f),
            SpaceXl = reader.Number("space.xl", 0f, 64f),
            FontSmall = reader.Number("font.small", 8f, 48f),
            FontBody = reader.Number("font.body", 8f, 48f),
            FontTitle = reader.Number("font.title", 8f, 48f),
            RadiusControl = reader.Number("radius.control", 0f, 16f),
            RadiusWindow = reader.Number("radius.window", 0f, 16f),
            BorderWidth = reader.Number("border.width", 0f, 4f),
            FocusWidth = reader.Number("focus.width", 0f, 4f),
            DisabledOpacity = reader.Number("opacity.disabled", 0.1f, 1f),
            OverlayOpacity = reader.Number("opacity.overlay", 0.1f, 1f),
            HoverSeconds = reader.Number("motion.hover", 0f, 2f),
            NoticeHoldSeconds = reader.Number("motion.notice_hold", 0f, 30f),
            NoticeFadeSeconds = reader.Number("motion.notice_fade", 0f, 5f),
        };
        error = reader.Finish();
        if (error.Length > 0)
            return false;
        theme = parsed;
        return true;
    }

    /// <summary>WCAG contrast ratio of two opaque colors, 1..21.</summary>
    public static float Contrast(Vector4 a, Vector4 b)
    {
        var first = Luminance(a);
        var second = Luminance(b);
        return (MathF.Max(first, second) + 0.05f) / (MathF.Min(first, second) + 0.05f);
    }

    /// <summary>The surface (of the three) on which <paramref name="color"/> has the least contrast, as that contrast.</summary>
    public float LowestContrast(Vector4 color) => MathF.Min(Contrast(color, Sunken), MathF.Min(Contrast(color, Window), Contrast(color, Raised)));

    /// <summary>A color for one of many named things (regions of a world): always the same for a name, as light and as strong as the other data colors.</summary>
    public Vector4 DataColor(string name)
    {
        var hash = 2166136261u;
        var number = 0u;
        foreach (var letter in name)
        {
            if (char.IsAsciiDigit(letter))
                number = number * 10u + letter - '0';
            else
                hash = (hash ^ letter) * 16777619u;
        }
        // Green to pink: red, orange and yellow mean that something is wrong. room_1 and room_2 lie far apart (golden section).
        var hue = (100u + (hash % 230u + number % 230u * 142u) % 230u) / 60f;
        var high = MathF.Max(DataWater.X, MathF.Max(DataWater.Y, DataWater.Z));
        var low = MathF.Min(DataWater.X, MathF.Min(DataWater.Y, DataWater.Z));
        return new Vector4(Channel(5f), Channel(3f), Channel(1f), DataWater.W);

        float Channel(float offset)
        {
            var at = (offset + hue) % 6f;
            return high - (high - low) * Math.Clamp(MathF.Min(at, 4f - at), 0f, 1f);
        }
    }

    /// <summary>The color of a <see cref="UiTone"/>.</summary>
    public Vector4 Tone(UiTone tone) => tone switch
    {
        UiTone.Primary => TextPrimary,
        UiTone.Secondary => TextSecondary,
        UiTone.Accent => Accent,
        UiTone.Success => Success,
        UiTone.Warning => Warning,
        UiTone.Error => Error,
        UiTone.Tuned => Tuned,
        UiTone.AiChanged => AiChanged,
        _ => TextMuted,
    };

    private static float Luminance(Vector4 color) => 0.2126f * Linear(color.X) + 0.7152f * Linear(color.Y) + 0.0722f * Linear(color.Z);

    private static float Linear(float value) => value <= 0.04045f ? value / 12.92f : MathF.Pow((value + 0.055f) / 1.055f, 2.4f);

    private static UiTheme LoadDefault()
    {
        if (!TryParse(DesignTokens.DefaultText, out var theme, out var error))
            throw new FormatException($"editor.theme: {error}");
        return theme;
    }

    /// <summary>Reads keys and collects what is missing, malformed or unknown.</summary>
    private sealed class Reader
    {
        private readonly ParamFile _file;
        private readonly HashSet<string> _known = new(StringComparer.Ordinal);
        private readonly List<string> _problems = [];
        private readonly List<UiThemeColor> _colors = [];

        public Reader(ParamFile file)
        {
            _file = file;
        }

        public IReadOnlyList<UiThemeColor> Colors => _colors;

        public Vector4 Color(string key)
        {
            var color = ParseColor(key);
            _colors.Add(new UiThemeColor(key, color));
            return color;
        }

        private Vector4 ParseColor(string key)
        {
            if (!TryGet(key, out var text))
                return Vector4.One;
            if (DesignTokens.TryParseColor(text, out var color))
                return color;
            _problems.Add($"{key}: expected rrggbb, got '{text}'");
            return Vector4.One;
        }

        public float Number(string key, float min, float max)
        {
            if (!TryGet(key, out var text))
                return min;
            if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max)
                return value;
            _problems.Add(FormattableString.Invariant($"{key}: expected a number {min}..{max}, got '{text}'"));
            return min;
        }

        public string Finish()
        {
            foreach (var key in _file.Keys)
            {
                if (!_known.Contains(key))
                    _problems.Add($"unknown key '{key}'");
            }
            return string.Join("; ", _problems);
        }

        private bool TryGet(string key, out string text)
        {
            _known.Add(key);
            if (_file.TryGetString(key, out text))
                return true;
            _problems.Add($"missing key '{key}'");
            return false;
        }
    }
}

/// <summary>A color token: its key in the theme file and its value.</summary>
public readonly record struct UiThemeColor(string Key, Vector4 Color);
