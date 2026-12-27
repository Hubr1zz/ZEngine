using System.Numerics;
using System.Text;
using ZEngine.Core;

namespace ZEngine.Render;

/*
 * ZEngine material mapping (.materials), D21: one group of keys per glTF material, next to the scene file with the same
 * base name (a2_shaft.glb -> a2_shaft.materials). Shared text rules of docs/模拟状态与回放格式.md §1 (ordinal key order,
 * LF, strict reading, every value written). Colors are sRGB RRGGBB without '#'.
 *
 *   material.<gltfName>.row = <row name>            primary palette row; "none" is allowed with shading = lit
 *   material.<gltfName>.row2 = none|<row name>      secondary row (moss, rust, dust ...)
 *   material.<gltfName>.row2_weight = 0..1
 *   material.<gltfName>.shading = palette|lit       D35 shading model: palette = D21 lookup, lit = texture color x colored
 *                                                   light (row, t and a unused; row2 and decals still blend in)
 *   material.<gltfName>.t = >= 0                    D21 texture color detail kept (0 = pure palette)
 *   material.<gltfName>.a = 0..1                    D21 / D35 pull of the base color toward avg_color x the row's shading
 *   material.<gltfName>.emissive = 0|1              1 = keeps its own color, unlit (D21 exit)
 *   material.<gltfName>.avg_color = RRGGBB          average texture color x baseColorFactor, written on import
 *   material.<gltfName>.emissive_color = RRGGBB     color of an emissive surface (sky panels, lamp glass); import default
 *                                                   = avg_color
 *   material.<gltfName>.ao_small = >= 0             D22 小尺度 AO 强度: multiplies ao.strength (default 1; 0 for thin cards
 *                                                   or lamps). Optional when reading (files from before D22), always written
 *   material.<gltfName>.wetness = 0..1              D23 wet surface (darker 受光位置 + main light sheen, wetness.wgsl);
 *                                                   optional when reading (0, files written before D23), always written
 *   material.<gltfName>.rain_dry = 0.05..20         rain wetness speed exponent (docs/雨淋潮湿.md 第 5 节): > 1 dries
 *                                                   faster, < 1 slower; optional (1), written only when not 1
 *   material.<gltfName>.hatch = 0|1                 pen strokes in the dark side and the penumbra (hatch.wgsl), for surfaces that
 *                                                   have texture coordinates: the lines follow them. Optional (0), written only
 *                                                   when 1; without effect with shading = lit
 *   material.<gltfName>.hatch_along = v|u           which texture axis the lines of hatch follow: v (up on walls), or u for
 *                                                   trim sheets, whose u runs along the piece (pillars, frames, rails).
 *                                                   Optional (v), written only when u
 *   material.<gltfName>.outline = building|foliage|decor   which values of outline.* draw its contour lines (outline.wgsl):
 *                                                   foliage for modelled plants, decor for props. Optional (building),
 *                                                   written only when not building; cards and grass are always foliage
 *   material.<gltfName>.specular = 0..4             D33 highlight of the lights and probes (specular.wgsl), only with shading =
 *                                                   lit. Optional (0 = none), written only when not 0
 *   material.<gltfName>.roughness = 0.1..1          D33 size of that highlight: small = small and sharp. Optional (0.4),
 *                                                   written only when not 0.4
 *   material.<gltfName>.brush_light = 0..4          painted band highlight of rough metal (brush_light.wgsl), only with
 *                                                   shading = lit: the alpha of the base color texture is the brush relief.
 *                                                   Does not move with the camera. Optional (0 = none), written only when not 0
 *   material.<gltfName>.transmission = 0..4         light through thin things (transmission.wgsl): 1 = as bright from behind as
 *                                                   from the front. The alpha of the base color texture says how thin each
 *                                                   place is (1 leaf, 0 stem; opaque textures = thin everywhere). Optional
 *                                                   (0 = none), written only when not 0; not together with brush_light
 *   material.<gltfName>.transmission_row = none|<row name>   palette row that colors that light; optional (none = the color
 *                                                   of the lit side), written only when not none
 *   material.<gltfName>.transmission_depth = 0..1   thickest body it gets through, m; optional (0.02), written only when not 0.02
 *   material.<gltfName>.emissive_kind = lamp|sky    D24 kind of an emissive surface: lamp is fogged like any surface
 *                                                   (D35), sky (sky panels, far openings) stays unfogged; import
 *                                                   default lamp; unused with emissive = 0
 *   include.<name> = <path>                         borrows the entries of another .materials file (a shared library of
 *                                                   models); path relative to the content root, <name> any [a-z0-9_]+. A
 *                                                   material is looked for in this file first, then in the included ones:
 *                                                   an entry written here replaces the borrowed one as a whole. Borrowed
 *                                                   entries no material uses are fine; the same material in two included
 *                                                   files is an error; an included file has no include lines itself
 *
 * The material name is everything between "material." and the last '.'. `ZTestbed --import-materials` writes the file;
 * on an existing file it keeps row / row2 / row2_weight / shading / t / a / emissive / emissive_color / emissive_kind / ao_small / wetness /
 * rain_dry / hatch / hatch_along / outline / specular / roughness / brush_light / transmission / transmission_row / transmission_depth, refreshes avg_color and adds
 * missing keys. It keeps the include lines and writes no entry for a material an included file has, unless the file had one.
 */

/// <summary>Mapping of one glTF material onto the palette.</summary>
public sealed record MaterialEntry(string Name, string Row, string Row2, float Row2Weight, float T, float A, bool Emissive, Vector3 AverageSrgb, Vector3 EmissiveSrgb, float AoSmall = 1f, float Wetness = 0f, float RainDry = 1f)
{
    public const string NoRow = "none";
    public const float MaxSpecular = 4f;
    public const float MaxBrushLight = 4f;
    public const float MinRoughness = 0.1f;
    public const float DefaultRoughness = 0.4f;
    public const float MaxTransmission = 4f;
    public const float MaxTransmissionDepth = 1f;
    public const float DefaultTransmissionDepth = 0.02f;

    /// <summary>D35 shading model (<c>shading = palette|lit</c>).</summary>
    public ShadingModel Shading { get; init; }

    /// <summary>D24 kind of an emissive surface (<c>emissive_kind = lamp|sky</c>).</summary>
    public EmissiveKind EmissiveKind { get; init; }

    /// <summary>Pen strokes in the dark side and the penumbra (<c>hatch = 1</c>).</summary>
    public bool Hatch { get; init; }

    /// <summary>The lines of <see cref="Hatch"/> follow the u axis of the texture instead of v (<c>hatch_along = u</c>).</summary>
    public bool HatchAlongU { get; init; }

    /// <summary>Whose contour lines it gets (<c>outline = building|foliage|decor</c>).</summary>
    public OutlineGroup Outline { get; init; }

    /// <summary>D33 highlight strength of a lit material (<c>specular</c>), 0 = none.</summary>
    public float Specular { get; init; }

    /// <summary>D33 size of the highlight (<c>roughness</c>).</summary>
    public float Roughness { get; init; } = DefaultRoughness;

    /// <summary>Painted band highlight of rough metal on a lit material (<c>brush_light</c>), 0 = none.</summary>
    public float BrushLight { get; init; }

    /// <summary>Light through a thin sheet (<c>transmission</c>), 0 = none.</summary>
    public float Transmission { get; init; }

    /// <summary>Palette row that colors it (<c>transmission_row</c>), <see cref="NoRow"/> = the color of the lit side.</summary>
    public string TransmissionRow { get; init; } = NoRow;

    /// <summary>Thickest body it gets through, m (<c>transmission_depth</c>).</summary>
    public float TransmissionDepth { get; init; } = DefaultTransmissionDepth;
}

/// <summary>One <c>include.&lt;name&gt; = &lt;path&gt;</c> line of a .materials file: a file it borrows entries from, relative to the content root.</summary>
public readonly record struct MaterialsInclude(string Name, string Path);

/// <summary>What a .materials file says: its own entries and the files it borrows entries from.</summary>
public sealed record MaterialsText(IReadOnlyList<MaterialEntry> Entries, IReadOnlyList<MaterialsInclude> Includes);

/// <summary>Reads, writes, imports and applies <c>.materials</c> files (format: header comment of this file).</summary>
public static partial class MaterialsFile
{
    public const string Header = "# ZEngine materials. Format: see src/ZEngine.Render/Palette/MaterialsFile.cs header comment";
    public const string Extension = ".materials";

    private const string Prefix = "material.";
    private const string IncludePrefix = "include.";

    /// <summary>The mapping file next to a scene file: same folder and base name, extension .materials.</summary>
    public static string PathFor(string scenePath) => Path.ChangeExtension(scenePath, Extension);

    public static IReadOnlyList<MaterialEntry> Load(string path) => Parse(File.ReadAllText(path), path);

    /// <summary>The file's own entries: <see cref="Read"/> without the include lines.</summary>
    public static IReadOnlyList<MaterialEntry> Parse(string text, string source) => Read(text, source).Entries;

    /// <summary>Strict parse; throws <see cref="FormatException"/> naming <paramref name="source"/> and the key.</summary>
    public static MaterialsText Read(string text, string source)
    {
        if (!ParamFile.TryParse(text, out var file, out var error))
            throw new FormatException($"{source}: {error}");
        try
        {
            var reader = new ParamReader(file);
            var includes = Includes(file);
            foreach (var include in includes)
                reader.GetString(IncludePrefix + include.Name);
            var entries = MaterialNames(reader.Keys).Select(name => ReadEntry(reader, name)).ToArray();
            reader.EnsureAllRead();
            return new MaterialsText(entries, includes);
        }
        catch (FormatException e)
        {
            throw new FormatException($"{source}: {e.Message}", e);
        }
    }

    /// <summary>The include lines of a file in ordinal name order; throws <see cref="FormatException"/> naming the key.</summary>
    public static IReadOnlyList<MaterialsInclude> Includes(ParamFile file)
    {
        var includes = new List<MaterialsInclude>();
        foreach (var key in file.Keys.Where(key => key.StartsWith(IncludePrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var name = key[IncludePrefix.Length..];
            file.TryGetString(key, out var path);
            if (name.Length == 0 || !name.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
                throw new FormatException($"{key}: the name after 'include.' must be [a-z0-9_]+");
            if (!path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) || path.Contains('\\') || Path.IsPathRooted(path))
                throw new FormatException($"{key} must name a {Extension} file relative to the content root, with '/', not '{path}'");
            includes.Add(new MaterialsInclude(name, path));
        }
        return includes;
    }

    /// <summary>Material names of all keys "material.&lt;name&gt;.&lt;field&gt;", in ordinal order.</summary>
    private static IEnumerable<string> MaterialNames(IEnumerable<string> keys)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal))
                continue;
            var dot = key.LastIndexOf('.');
            if (dot > Prefix.Length)
                names.Add(key[Prefix.Length..dot]);
        }
        return names;
    }

    private static MaterialEntry ReadEntry(ParamReader reader, string name)
    {
        var prefix = $"{Prefix}{name}.";
        var weight = reader.GetFloat(prefix + "row2_weight");
        if (weight < 0f || weight > 1f)
            throw new FormatException($"{prefix}row2_weight must be 0..1");
        var t = reader.GetFloat(prefix + "t");
        if (t < 0f)
            throw new FormatException($"{prefix}t must be >= 0");
        var a = reader.GetFloat(prefix + "a");
        if (a < 0f || a > 1f)
            throw new FormatException($"{prefix}a must be 0..1");
        var emissive = PaletteFile.ReadFlag(reader, prefix + "emissive");
        var average = PaletteFile.ReadColor(reader, prefix + "avg_color");
        var emissiveColor = PaletteFile.ReadColor(reader, prefix + "emissive_color");
        var aoSmall = 1f;
        if (reader.Has(prefix + "ao_small"))
            aoSmall = reader.GetFloat(prefix + "ao_small");
        if (aoSmall < 0f)
            throw new FormatException($"{prefix}ao_small must be >= 0");
        var wetness = 0f;
        if (reader.Has(prefix + "wetness"))
            wetness = reader.GetFloat(prefix + "wetness");
        if (wetness < 0f || wetness > 1f)
            throw new FormatException($"{prefix}wetness must be 0..1");
        var rainDry = 1f;
        if (reader.Has(prefix + "rain_dry"))
            rainDry = reader.GetFloat(prefix + "rain_dry");
        if (rainDry < 0.05f || rainDry > 20f)
            throw new FormatException($"{prefix}rain_dry must be 0.05..20");
        var hatch = reader.Has(prefix + "hatch") && PaletteFile.ReadFlag(reader, prefix + "hatch");
        var along = reader.Has(prefix + "hatch_along") ? reader.GetString(prefix + "hatch_along") : "v";
        if (along is not ("v" or "u"))
            throw new FormatException($"{prefix}hatch_along must be v or u, not '{along}'");
        var outlineText = reader.Has(prefix + "outline") ? reader.GetString(prefix + "outline") : "building";
        if (!TryParseOutline(outlineText, out var outline))
            throw new FormatException($"{prefix}outline must be building, foliage or decor, not '{outlineText}'");
        var specular = 0f;
        if (reader.Has(prefix + "specular"))
            specular = reader.GetFloat(prefix + "specular");
        if (specular < 0f || specular > MaterialEntry.MaxSpecular)
            throw new FormatException($"{prefix}specular must be 0..4");
        var roughness = MaterialEntry.DefaultRoughness;
        if (reader.Has(prefix + "roughness"))
            roughness = reader.GetFloat(prefix + "roughness");
        if (roughness < MaterialEntry.MinRoughness || roughness > 1f)
            throw new FormatException($"{prefix}roughness must be 0.1..1");
        var brushLight = 0f;
        if (reader.Has(prefix + "brush_light"))
            brushLight = reader.GetFloat(prefix + "brush_light");
        if (brushLight < 0f || brushLight > MaterialEntry.MaxBrushLight)
            throw new FormatException($"{prefix}brush_light must be 0..4");
        var (transmission, transmissionRow, transmissionDepth) = ReadTransmission(reader, prefix);
        if (transmission > 0f && brushLight > 0f)
            throw new FormatException($"{prefix}transmission and brush_light cannot be used together (both read the alpha of the base color texture)");
        var shadingText = reader.GetString(prefix + "shading");
        if (!TryParseShading(shadingText, out var shading))
            throw new FormatException($"{prefix}shading must be palette or lit, not '{shadingText}'");
        var kindText = reader.GetString(prefix + "emissive_kind");
        if (!TryParseEmissiveKind(kindText, out var kind))
            throw new FormatException($"{prefix}emissive_kind must be lamp or sky, not '{kindText}'");
        return new MaterialEntry(name, reader.GetString(prefix + "row"), reader.GetString(prefix + "row2"), weight, t, a, emissive, average, emissiveColor, aoSmall, wetness, rainDry) { Shading = shading, EmissiveKind = kind, Hatch = hatch, HatchAlongU = along == "u", Outline = outline, Specular = specular, Roughness = roughness, BrushLight = brushLight, Transmission = transmission, TransmissionRow = transmissionRow, TransmissionDepth = transmissionDepth };
    }

    /// <summary>The optional transmission keys of a material, the same in .materials and .dressing files.</summary>
    internal static (float Strength, string Row, float Depth) ReadTransmission(ParamReader reader, string prefix)
    {
        var strength = 0f;
        if (reader.Has(prefix + "transmission"))
            strength = reader.GetFloat(prefix + "transmission");
        if (strength < 0f || strength > MaterialEntry.MaxTransmission)
            throw new FormatException($"{prefix}transmission must be 0..4");
        var row = MaterialEntry.NoRow;
        if (reader.Has(prefix + "transmission_row"))
            row = reader.GetString(prefix + "transmission_row");
        var depth = MaterialEntry.DefaultTransmissionDepth;
        if (reader.Has(prefix + "transmission_depth"))
            depth = reader.GetFloat(prefix + "transmission_depth");
        if (depth < 0f || depth > MaterialEntry.MaxTransmissionDepth)
            throw new FormatException($"{prefix}transmission_depth must be 0..1");
        return (strength, row, depth);
    }

    private static bool TryParseEmissiveKind(string text, out EmissiveKind kind)
    {
        kind = EmissiveKind.Lamp;
        if (text == "sky")
            kind = EmissiveKind.Sky;
        return text is "lamp" or "sky";
    }

    private static bool TryParseOutline(string text, out OutlineGroup group)
    {
        group = text switch { "foliage" => OutlineGroup.Foliage, "decor" => OutlineGroup.Decor, _ => OutlineGroup.Building };
        return text is "building" or "foliage" or "decor";
    }

    private static string FormatEmissiveKind(EmissiveKind kind)
    {
        if (kind == EmissiveKind.Sky)
            return "sky";
        return "lamp";
    }

    private static bool TryParseShading(string text, out ShadingModel shading)
    {
        shading = ShadingModel.Palette;
        if (text == "lit")
            shading = ShadingModel.Lit;
        return text is "palette" or "lit";
    }

    private static string FormatShading(ShadingModel shading)
    {
        if (shading == ShadingModel.Lit)
            return "lit";
        return "palette";
    }

    /// <summary>Header line plus every key in ordinal order; parsing the result gives back the same text.</summary>
    public static string Write(IEnumerable<MaterialEntry> entries, IEnumerable<MaterialsInclude>? includes = null)
    {
        var writer = new ParamWriter();
        foreach (var include in includes ?? [])
            writer.Set(IncludePrefix + include.Name, include.Path);
        foreach (var entry in entries)
        {
            var prefix = $"{Prefix}{entry.Name}.";
            writer.Set(prefix + "row", entry.Row);
            writer.Set(prefix + "row2", entry.Row2);
            writer.Set(prefix + "row2_weight", entry.Row2Weight);
            writer.Set(prefix + "shading", FormatShading(entry.Shading));
            writer.Set(prefix + "t", entry.T);
            writer.Set(prefix + "a", entry.A);
            writer.Set(prefix + "emissive", entry.Emissive ? 1 : 0);
            writer.Set(prefix + "avg_color", OkLab.FormatHex(entry.AverageSrgb));
            writer.Set(prefix + "emissive_color", OkLab.FormatHex(entry.EmissiveSrgb));
            writer.Set(prefix + "emissive_kind", FormatEmissiveKind(entry.EmissiveKind));
            writer.Set(prefix + "ao_small", entry.AoSmall);
            writer.Set(prefix + "wetness", entry.Wetness);
            // Optional: written only when not the default, so files without rain stay unchanged.
            if (entry.RainDry != 1f)
                writer.Set(prefix + "rain_dry", entry.RainDry);
            if (entry.Hatch)
                writer.Set(prefix + "hatch", 1);
            if (entry.HatchAlongU)
                writer.Set(prefix + "hatch_along", "u");
            if (entry.Outline != OutlineGroup.Building)
                writer.Set(prefix + "outline", entry.Outline == OutlineGroup.Foliage ? "foliage" : "decor");
            if (entry.Specular != 0f)
                writer.Set(prefix + "specular", entry.Specular);
            if (entry.Roughness != MaterialEntry.DefaultRoughness)
                writer.Set(prefix + "roughness", entry.Roughness);
            if (entry.BrushLight != 0f)
                writer.Set(prefix + "brush_light", entry.BrushLight);
            if (entry.Transmission != 0f)
                writer.Set(prefix + "transmission", entry.Transmission);
            if (entry.TransmissionRow != MaterialEntry.NoRow)
                writer.Set(prefix + "transmission_row", entry.TransmissionRow);
            if (entry.TransmissionDepth != MaterialEntry.DefaultTransmissionDepth)
                writer.Set(prefix + "transmission_depth", entry.TransmissionDepth);
        }
        var text = new StringBuilder();
        text.Append(Header).Append('\n');
        writer.AppendTo(text);
        return text.ToString();
    }

    /// <summary>
    /// Entries for every glTF material of <paramref name="scene"/>. Values a person wrote in <paramref name="existing"/>
    /// (read leniently: missing keys are filled in) are kept; avg_color is always recomputed; new materials get the
    /// palette's first primary row. Entries for materials that are no longer in the scene are dropped (logged).
    /// </summary>
    /// <param name="library">What the file borrows: a material it has gets an entry only when <paramref name="existing"/> has one.</param>
    public static IReadOnlyList<MaterialEntry> Import(Scene scene, ParamFile? existing, Palette palette, TextWriter log, MaterialsLibrary? library = null)
    {
        var entries = new SortedDictionary<string, MaterialEntry>(StringComparer.Ordinal);
        var written = existing == null ? [] : MaterialNames(existing.Keys).ToHashSet(StringComparer.Ordinal);
        foreach (var material in scene.Materials.Where(IsFileMaterial))
        {
            if (entries.ContainsKey(material.Name) || (library?.Find(material.Name) != null && !written.Contains(material.Name)))
                continue;
            var entry = NewEntry(material, palette);
            if (existing != null)
                entry = Merge(existing, entry);
            entries.Add(material.Name, entry);
        }
        if (existing != null)
        {
            foreach (var name in MaterialNames(existing.Keys).Where(name => !entries.ContainsKey(name)))
                log.WriteLine($"materials: dropped '{name}' (no such material in {scene.Name})");
        }
        return entries.Values.ToArray();
    }

    /// <summary>What an import writes for a material no file mentions.</summary>
    public static MaterialEntry NewEntry(Material material, Palette palette)
    {
        var row = palette.FirstPrimaryRow?.Name ?? throw new FormatException($"palette '{palette.Name}' has no primary row");
        var average = OkLab.LinearToSrgb(material.AverageColor);
        return new MaterialEntry(material.Name, row, MaterialEntry.NoRow, 0f, 0f, 0f, material.Emissive, average, average);
    }

    private static MaterialEntry Merge(ParamFile existing, MaterialEntry entry)
    {
        var prefix = $"{Prefix}{entry.Name}.";
        if (existing.TryGetString(prefix + "row", out var row))
            entry = entry with { Row = row };
        if (existing.TryGetString(prefix + "row2", out var row2))
            entry = entry with { Row2 = row2 };
        if (existing.TryGetFloat(prefix + "row2_weight", out var weight))
            entry = entry with { Row2Weight = Math.Clamp(weight, 0f, 1f) };
        if (existing.TryGetString(prefix + "shading", out var shadingText) && TryParseShading(shadingText, out var shading))
            entry = entry with { Shading = shading };
        if (existing.TryGetFloat(prefix + "t", out var t))
            entry = entry with { T = MathF.Max(t, 0f) };
        if (existing.TryGetFloat(prefix + "a", out var a))
            entry = entry with { A = Math.Clamp(a, 0f, 1f) };
        if (existing.TryGetFloat(prefix + "emissive", out var emissive))
            entry = entry with { Emissive = emissive >= 0.5f };
        if (existing.TryGetString(prefix + "emissive_color", out var text) && OkLab.TryParseHex(text, out var emissiveColor))
            entry = entry with { EmissiveSrgb = emissiveColor };
        if (existing.TryGetString(prefix + "emissive_kind", out var kindText) && TryParseEmissiveKind(kindText, out var kind))
            entry = entry with { EmissiveKind = kind };
        if (existing.TryGetFloat(prefix + "ao_small", out var aoSmall))
            entry = entry with { AoSmall = MathF.Max(aoSmall, 0f) };
        if (existing.TryGetFloat(prefix + "wetness", out var wetness))
            entry = entry with { Wetness = Math.Clamp(wetness, 0f, 1f) };
        if (existing.TryGetFloat(prefix + "rain_dry", out var rainDry))
            entry = entry with { RainDry = Math.Clamp(rainDry, 0.05f, 20f) };
        if (existing.TryGetFloat(prefix + "hatch", out var hatch))
            entry = entry with { Hatch = hatch >= 0.5f };
        if (existing.TryGetString(prefix + "hatch_along", out var along))
            entry = entry with { HatchAlongU = along == "u" };
        if (existing.TryGetString(prefix + "outline", out var outlineText) && TryParseOutline(outlineText, out var outline))
            entry = entry with { Outline = outline };
        if (existing.TryGetFloat(prefix + "specular", out var specular))
            entry = entry with { Specular = Math.Clamp(specular, 0f, MaterialEntry.MaxSpecular) };
        if (existing.TryGetFloat(prefix + "roughness", out var roughness))
            entry = entry with { Roughness = Math.Clamp(roughness, MaterialEntry.MinRoughness, 1f) };
        if (existing.TryGetFloat(prefix + "brush_light", out var brushLight))
            entry = entry with { BrushLight = Math.Clamp(brushLight, 0f, MaterialEntry.MaxBrushLight) };
        if (existing.TryGetFloat(prefix + "transmission", out var transmission))
            entry = entry with { Transmission = Math.Clamp(transmission, 0f, MaterialEntry.MaxTransmission) };
        if (existing.TryGetString(prefix + "transmission_row", out var transmissionRow))
            entry = entry with { TransmissionRow = transmissionRow };
        if (existing.TryGetFloat(prefix + "transmission_depth", out var transmissionDepth))
            entry = entry with { TransmissionDepth = Math.Clamp(transmissionDepth, 0f, MaterialEntry.MaxTransmissionDepth) };
        return entry;
    }

    /// <summary>
    /// Applies the mapping to the scene's materials (row names resolved in <paramref name="palette"/>). Every glTF material
    /// needs exactly one entry and every entry a material; unknown rows are errors (a lit material may have row "none").
    /// Throws <see cref="FormatException"/>.
    /// </summary>
    /// <param name="allowGaps">A material without an entry shows as a new import would, and entries without a material are ignored (editor, between edits).</param>
    /// <param name="owner">Only the materials this scene file placed (<see cref="Scene.MaterialFiles"/>); null = all of the scene.</param>
    /// <param name="library">What the file borrows (its include lines): used for a material without an entry in <paramref name="entries"/>.</param>
    public static void Apply(Scene scene, IReadOnlyList<MaterialEntry> entries, Palette palette, string source, bool allowGaps = false, string? owner = null, MaterialsLibrary? library = null)
    {
        var file = source;
        var byName = new Dictionary<string, MaterialEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
            byName[entry.Name] = entry;
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < scene.Materials.Count; i++)
        {
            var material = scene.Materials[i];
            if (!IsFileMaterial(material) || !IsOwned(scene, i, owner))
                continue;
            source = file;
            if (!byName.TryGetValue(material.Name, out var entry) && library?.Find(material.Name) is { } borrowed)
                (entry, source) = (borrowed.Entry, borrowed.Path);
            if (entry == null && allowGaps)
                entry = NewEntry(material, palette);
            if (entry == null)
                throw new FormatException($"{source}: no entry for material '{material.Name}' (run ZTestbed --import-materials)");
            used.Add(material.Name);
            var primaryRow = 0u;
            if (entry.Shading != ShadingModel.Lit || entry.Row != MaterialEntry.NoRow)
            {
                var row = palette.FindRow(entry.Row) ?? throw new FormatException($"{source}: material.{entry.Name}.row: palette '{palette.Name}' has no row '{entry.Row}'");
                primaryRow = (uint)row.Index;
            }
            var secondaryRow = 0u;
            var secondaryWeight = 0f;
            if (entry.Row2 != MaterialEntry.NoRow)
            {
                var row2 = palette.FindRow(entry.Row2) ?? throw new FormatException($"{source}: material.{entry.Name}.row2: palette '{palette.Name}' has no row '{entry.Row2}'");
                secondaryRow = (uint)row2.Index;
                secondaryWeight = entry.Row2Weight;
            }
            var transmissionRow = GpuMaterial.NoRow;
            if (entry.TransmissionRow != MaterialEntry.NoRow)
            {
                var through = palette.FindRow(entry.TransmissionRow) ?? throw new FormatException($"{source}: material.{entry.Name}.transmission_row: palette '{palette.Name}' has no row '{entry.TransmissionRow}'");
                transmissionRow = (uint)through.Index;
            }
            scene.Materials[i] = material with
            {
                PaletteRow = primaryRow,
                Shading = entry.Shading,
                SecondaryRow = secondaryRow,
                SecondaryWeight = secondaryWeight,
                T = entry.T,
                CoeffA = entry.A,
                Emissive = entry.Emissive,
                AverageColor = OkLab.SrgbToLinear(entry.AverageSrgb),
                EmissiveColor = OkLab.SrgbToLinear(entry.EmissiveSrgb),
                EmissiveKind = entry.EmissiveKind,
                SmallAoStrength = entry.AoSmall,
                Wetness = entry.Wetness,
                RainDry = entry.RainDry,
                Hatch = entry.Hatch,
                HatchAlongU = entry.HatchAlongU,
                Outline = entry.Outline,
                Specular = entry.Specular,
                Roughness = entry.Roughness,
                BrushLight = entry.BrushLight,
                Transmission = entry.Transmission,
                TransmissionRow = transmissionRow,
                TransmissionDepth = entry.TransmissionDepth,
            };
        }
        var extra = byName.Keys.Where(name => !used.Contains(name)).Order(StringComparer.Ordinal).ToArray();
        if (extra.Length > 0 && !allowGaps)
            throw new FormatException($"{file}: entries for materials that are not in scene '{scene.Name}': {string.Join(", ", extra)}");
    }

    /// <summary>
    /// Applies <see cref="PathFor"/>(<paramref name="scenePath"/>) when it exists, with the files it includes (looked for
    /// below <see cref="Scene.AssetRoot"/>), and chains their bytes into <see cref="Scene.SourceHash"/> (each read once);
    /// returns its path or null.
    /// </summary>
    public static string? ApplyIfPresent(Scene scene, string scenePath, Palette palette, bool allowGaps = false)
    {
        var path = PathFor(scenePath);
        if (!File.Exists(path))
            return null;
        Apply(scene, File.ReadAllBytes(path), path, palette, allowGaps, null, bytes => scene.AppendSource(bytes));
        return path;
    }

    /// <summary>Applies the bytes of the .materials file <paramref name="path"/> with the files it includes; <paramref name="read"/> gets the bytes of each, the file's own first.</summary>
    public static void Apply(Scene scene, byte[] bytes, string path, Palette palette, bool allowGaps, string? owner, Action<byte[]> read)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true);
        var text = Read(reader.ReadToEnd(), path);
        var library = MaterialsLibrary.Load(text.Includes, scene.AssetRoot, path);
        Apply(scene, text.Entries, palette, path, allowGaps, owner, library);
        read(bytes);
        foreach (var included in library.Sources)
            read(included);
    }

    /// <summary>Materials that come from the scene file (not the engine's fallback for meshes without a material).</summary>
    private static bool IsFileMaterial(Material material) => !material.IsEngineDefault;
}
