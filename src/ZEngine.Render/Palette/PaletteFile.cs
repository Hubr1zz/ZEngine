using System.Numerics;
using System.Text;
using ZEngine.Core;

namespace ZEngine.Render;

/*
 * ZEngine palette file (.palette), D21/D22. Shared text rules of docs/模拟状态与回放格式.md §1: one `key = value` per
 * line, keys with at least two segments, keys in ordinal order, LF, strict reading (missing / unknown / malformed keys
 * are errors), every value written except an ink that is not set. Colors are sRGB written as six hex digits RRGGBB without '#' ('#' starts a comment
 * in this format).
 *
 *   palette.name = a2_shaft.open
 *   row.<name>.index = 0..255              row number shared by primary and secondary rows (= palette texture v)
 *   row.<name>.secondary = 0|1             1 = secondary row (moss, rust, dust ...), blended in by material weight
 *   row.<name>.stop_count = N              1..16
 *   row.<name>.stop.<i>.pos = 0..1         受光位置 of the stop: 0 = back-lit end, 1 = brightest; non-decreasing in i
 *   row.<name>.stop.<i>.color = RRGGBB     sRGB; interpolated in OKLab between stops
 *   row.<name>.edge = RRGGBB               D22 edge color: penumbra and terminator band blend toward it
 *   row.<name>.ink = RRGGBB                color of the hatching lines (hatch.wgsl); optional: without it the lines have
 *                                          the color of the first stop with its OKLab lightness x 0.8
 *   row.<name>.ramp.steps = 0|2..255       0 = always the soft curve (smoothstep); n = n levels for the soft stair of
 *                                          palette.stepping (params palette.steps >= 2 overrides n; vol_sun / vol_lamp:
 *                                          vol.*_steps = 0 uses n)
 *   row.<name>.ramp.dither = >= 0          seam dither width in light-position units, scaled by the stepping (IGN noise)
 *
 * Row names are one key segment (no '.'). Rows that a palette does not define render magenta.
 */

/// <summary>One color stop of a palette row (sRGB 0..1 as written in the file).</summary>
public sealed record PaletteStop(float Position, Vector3 Srgb);

/// <summary>One palette row: color stops along 受光位置, D22 edge color and ramp.</summary>
public sealed record PaletteRow(string Name, int Index, bool Secondary, IReadOnlyList<PaletteStop> Stops, Vector3 Edge, int RampSteps, float RampDither)
{
    /// <summary>Lightness of the hatching lines relative to the first stop when the row sets no ink.</summary>
    public const float DefaultInkLightness = 0.8f;

    /// <summary>Color of the hatching lines (sRGB); null = made from the first stop.</summary>
    public Vector3? Ink { get; init; }

    /// <summary>Color of the hatching lines in OKLab.</summary>
    public Vector3 InkOkLab()
    {
        if (Ink is { } ink)
            return OkLab.FromLinearSrgb(OkLab.SrgbToLinear(ink));
        var dark = SampleOkLab(0f);
        return dark with { X = dark.X * DefaultInkLightness };
    }

    /// <summary>Stop colors converted to OKLab, in stop order.</summary>
    public Vector3[] StopsOkLab() => Stops.Select(stop => OkLab.FromLinearSrgb(OkLab.SrgbToLinear(stop.Srgb))).ToArray();

    /// <summary>OKLab color at light position <paramref name="x"/> (clamped to the first / last stop).</summary>
    public Vector3 SampleOkLab(float x)
    {
        var colors = StopsOkLab();
        if (x <= Stops[0].Position)
            return colors[0];
        for (var i = 1; i < Stops.Count; i++)
        {
            if (x > Stops[i].Position)
                continue;
            var span = Stops[i].Position - Stops[i - 1].Position;
            if (span <= 0f)
                return colors[i];
            return Vector3.Lerp(colors[i - 1], colors[i], (x - Stops[i - 1].Position) / span);
        }
        return colors[^1];
    }

    /// <summary><see cref="SampleOkLab"/> as sRGB 0..1, for showing it in a panel.</summary>
    public Vector3 SampleSrgb(float x) => Vector3.Clamp(OkLab.LinearToSrgb(OkLab.ToLinearSrgb(SampleOkLab(x))), Vector3.Zero, Vector3.One);
}

/// <summary>A region palette (D21): rows indexed 0..255, one state (e.g. louver open) per file.</summary>
public sealed class Palette
{
    public const int MaxRows = 256;
    public const int MaxStops = 16;

    public Palette(string name, IEnumerable<PaletteRow> rows)
    {
        Name = name;
        Rows = rows.OrderBy(row => row.Index).ToArray();
    }

    public string Name { get; }

    /// <summary>Rows sorted by index.</summary>
    public IReadOnlyList<PaletteRow> Rows { get; }

    /// <summary>Built-in palette (scene.palette_open/closed = default): one grey row, linear 0.05 to 0.9, soft ramp.</summary>
    public static Palette Default { get; } = CreateDefault();

    public PaletteRow? FindRow(string name)
    {
        // A loop rather than LINQ: the renderer looks decal rows up every frame and must not allocate.
        for (var i = 0; i < Rows.Count; i++)
        {
            if (Rows[i].Name == name)
                return Rows[i];
        }
        return null;
    }

    /// <summary>Primary row with the lowest index (the row new materials get), or null when there is none.</summary>
    public PaletteRow? FirstPrimaryRow => Rows.FirstOrDefault(row => !row.Secondary);

    private static Palette CreateDefault()
    {
        var dark = OkLab.LinearToSrgb(new Vector3(0.05f));
        var bright = OkLab.LinearToSrgb(new Vector3(0.9f));
        var middle = OkLab.LinearToSrgb(OkLab.ToLinearSrgb(Vector3.Lerp(OkLab.FromLinearSrgb(new Vector3(0.05f)), OkLab.FromLinearSrgb(new Vector3(0.9f)), 0.5f)));
        return new Palette("default", [new PaletteRow("grey", 0, false, [new PaletteStop(0f, dark), new PaletteStop(1f, bright)], middle, 0, 0f)]);
    }
}

/// <summary>Reads and writes <see cref="Palette"/> text (format: header comment of this file).</summary>
public static class PaletteFile
{
    public const string Header = "# ZEngine palette. Format: see src/ZEngine.Render/Palette/PaletteFile.cs header comment";

    /// <summary>Value of scene.palette_open / scene.palette_closed that selects <see cref="Palette.Default"/>.</summary>
    public const string BuiltinName = "default";

    public static Palette Load(string path) => Parse(File.ReadAllText(path), path);

    /// <summary>Strict parse; throws <see cref="FormatException"/> naming <paramref name="source"/> and the key.</summary>
    public static Palette Parse(string text, string source)
    {
        if (!ParamFile.TryParse(text, out var file, out var error))
            throw new FormatException($"{source}: {error}");
        try
        {
            return Read(file);
        }
        catch (FormatException e)
        {
            throw new FormatException($"{source}: {e.Message}", e);
        }
    }

    private static Palette Read(ParamFile file)
    {
        var reader = new ParamReader(file);
        var name = reader.GetString("palette.name");
        var rowNames = reader.Keys.Where(key => key.StartsWith("row.", StringComparison.Ordinal) && key.EndsWith(".index", StringComparison.Ordinal)).Select(key => key["row.".Length..^".index".Length]).ToArray();
        var rows = new List<PaletteRow>();
        var indices = new HashSet<int>();
        foreach (var rowName in rowNames)
        {
            if (rowName.Length == 0 || rowName.Contains('.'))
                throw new FormatException($"invalid row name '{rowName}' (one key segment, no '.')");
            var row = ReadRow(reader, rowName);
            if (!indices.Add(row.Index))
                throw new FormatException($"row.{rowName}.index: index {row.Index} is used by another row");
            rows.Add(row);
        }
        reader.EnsureAllRead();
        return new Palette(name, rows);
    }

    private static PaletteRow ReadRow(ParamReader reader, string name)
    {
        var prefix = $"row.{name}.";
        var index = reader.GetInt32(prefix + "index");
        if (index < 0 || index >= Palette.MaxRows)
            throw new FormatException($"{prefix}index must be 0..{Palette.MaxRows - 1}");
        var secondary = ReadFlag(reader, prefix + "secondary");
        var stopCount = reader.GetInt32(prefix + "stop_count");
        if (stopCount < 1 || stopCount > Palette.MaxStops)
            throw new FormatException($"{prefix}stop_count must be 1..{Palette.MaxStops}");
        var stops = new PaletteStop[stopCount];
        for (var i = 0; i < stopCount; i++)
        {
            var position = reader.GetFloat($"{prefix}stop.{i}.pos");
            if (position < 0f || position > 1f)
                throw new FormatException($"{prefix}stop.{i}.pos must be 0..1");
            if (i > 0 && position < stops[i - 1].Position)
                throw new FormatException($"{prefix}stop.{i}.pos must not be below stop {i - 1}");
            stops[i] = new PaletteStop(position, ReadColor(reader, $"{prefix}stop.{i}.color"));
        }
        var edge = ReadColor(reader, prefix + "edge");
        Vector3? ink = null;
        if (reader.Has(prefix + "ink"))
            ink = ReadColor(reader, prefix + "ink");
        var steps = reader.GetInt32(prefix + "ramp.steps");
        if (steps < 0 || steps == 1 || steps > 255)
            throw new FormatException($"{prefix}ramp.steps must be 0 (soft) or 2..255");
        var dither = reader.GetFloat(prefix + "ramp.dither");
        if (dither < 0f)
            throw new FormatException($"{prefix}ramp.dither must be >= 0");
        return new PaletteRow(name, index, secondary, stops, edge, steps, dither) { Ink = ink };
    }

    internal static bool ReadFlag(ParamReader reader, string key)
    {
        var value = reader.GetInt32(key);
        if (value != 0 && value != 1)
            throw new FormatException($"key '{key}' must be 0 or 1");
        return value == 1;
    }

    internal static Vector3 ReadColor(ParamReader reader, string key)
    {
        if (!OkLab.TryParseHex(reader.GetString(key), out var color))
            throw new FormatException($"key '{key}' must be an sRGB color RRGGBB (six hex digits, no '#')");
        return color;
    }

    /// <summary>Header line plus every key in ordinal order; parsing the result gives back the same text.</summary>
    public static string Write(Palette palette)
    {
        var writer = new ParamWriter();
        writer.Set("palette.name", palette.Name);
        foreach (var row in palette.Rows)
        {
            var prefix = $"row.{row.Name}.";
            writer.Set(prefix + "index", row.Index);
            writer.Set(prefix + "secondary", row.Secondary ? 1 : 0);
            writer.Set(prefix + "stop_count", row.Stops.Count);
            for (var i = 0; i < row.Stops.Count; i++)
            {
                writer.Set($"{prefix}stop.{i}.pos", row.Stops[i].Position);
                writer.Set($"{prefix}stop.{i}.color", OkLab.FormatHex(row.Stops[i].Srgb));
            }
            writer.Set(prefix + "edge", OkLab.FormatHex(row.Edge));
            if (row.Ink is { } ink)
                writer.Set(prefix + "ink", OkLab.FormatHex(ink));
            writer.Set(prefix + "ramp.steps", row.RampSteps);
            writer.Set(prefix + "ramp.dither", row.RampDither);
        }
        var text = new StringBuilder();
        text.Append(Header).Append('\n');
        writer.AppendTo(text);
        return text.ToString();
    }

    /// <summary>
    /// Louver-closed state derived from the open one: every color (stops, edge and ink) shifted in OKLab by
    /// <paramref name="deltaL"/> and <paramref name="deltaB"/> (spec: L -0.08, b -0.015, darker and cooler).
    /// </summary>
    public static Palette Derive(Palette source, string name, float deltaL, float deltaB)
    {
        var rows = source.Rows.Select(row => row with
        {
            Stops = row.Stops.Select(stop => stop with { Srgb = Shift(stop.Srgb, deltaL, deltaB) }).ToArray(),
            Edge = Shift(row.Edge, deltaL, deltaB),
            Ink = row.Ink is { } ink ? Shift(ink, deltaL, deltaB) : null,
        });
        return new Palette(name, rows);
    }

    private static Vector3 Shift(Vector3 srgb, float deltaL, float deltaB)
    {
        var lab = OkLab.FromLinearSrgb(OkLab.SrgbToLinear(srgb));
        return OkLab.LinearToSrgb(OkLab.GamutClip(new Vector3(lab.X + deltaL, lab.Y, lab.Z + deltaB)));
    }
}
