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
 *   material.<gltfName>.specular = 0..4             D33 highlight of the lights and probes (specular.wgsl), only with shading =
 *                                                   lit. Optional (0 = none), written only when not 0
 *   material.<gltfName>.roughness = 0.1..1          D33 size of that highlight: small = small and sharp. Optional (0.4),
 *                                                   written only when not 0.4
 *   material.<gltfName>.brush_light = 0..4          painted band highlight of rough metal (brush_light.wgsl), only with
 *                                                   shading = lit: the alpha of the base color texture is the brush relief.
 *                                                   Does not move with the camera. Optional (0 = none), written only when not 0
 *   material.<gltfName>.emissive_kind = lamp|sky    D24 kind of an emissive surface: lamp is fogged like any surface
 *                                                   (D35), sky (sky panels, far openings) stays unfogged; import
 *                                                   default lamp; unused with emissive = 0
 *
 * The material name is everything between "material." and the last '.'. `ZTestbed --import-materials` writes the file;
 * on an existing file it keeps row / row2 / row2_weight / shading / t / a / emissive / emissive_color / emissive_kind / ao_small / wetness /
 * rain_dry / hatch / hatch_along / specular / roughness / brush_light, refreshes avg_color and adds
 * missing keys.
 */

/// <summary>Mapping of one glTF material onto the palette.</summary>
public sealed record MaterialEntry(string Name, string Row, string Row2, float Row2Weight, float T, float A, bool Emissive, Vector3 AverageSrgb, Vector3 EmissiveSrgb, float AoSmall = 1f, float Wetness = 0f, float RainDry = 1f)
{
    public const string NoRow = "none";
    public const float MaxSpecular = 4f;
    public const float MaxBrushLight = 4f;
    public const float MinRoughness = 0.1f;
    public const float DefaultRoughness = 0.4f;

    /// <summary>D35 shading model (<c>shading = palette|lit</c>).</summary>
    public ShadingModel Shading { get; init; }

    /// <summary>D24 kind of an emissive surface (<c>emissive_kind = lamp|sky</c>).</summary>
    public EmissiveKind EmissiveKind { get; init; }

    /// <summary>Pen strokes in the dark side and the penumbra (<c>hatch = 1</c>).</summary>
    public bool Hatch { get; init; }

    /// <summary>The lines of <see cref="Hatch"/> follow the u axis of the texture instead of v (<c>hatch_along = u</c>).</summary>
    public bool HatchAlongU { get; init; }

    /// <summary>D33 highlight strength of a lit material (<c>specular</c>), 0 = none.</summary>
    public float Specular { get; init; }

    /// <summary>D33 size of the highlight (<c>roughness</c>).</summary>
    public float Roughness { get; init; } = DefaultRoughness;

    /// <summary>Painted band highlight of rough metal on a lit material (<c>brush_light</c>), 0 = none.</summary>
    public float BrushLight { get; init; }
}

/// <summary>Reads, writes, imports and applies <c>.materials</c> files (format: header comment of this file).</summary>
public static partial class MaterialsFile
{
    public const string Header = "# ZEngine materials. Format: see src/ZEngine.Render/Palette/MaterialsFile.cs header comment";
    public const string Extension = ".materials";

    private const string Prefix = "material.";

    /// <summary>The mapping file next to a scene file: same folder and base name, extension .materials.</summary>
    public static string PathFor(string scenePath) => Path.ChangeExtension(scenePath, Extension);

    public static IReadOnlyList<MaterialEntry> Load(string path) => Parse(File.ReadAllText(path), path);

    /// <summary>Strict parse; throws <see cref="FormatException"/> naming <paramref name="source"/> and the key.</summary>
    public static IReadOnlyList<MaterialEntry> Parse(string text, string source)
    {
        if (!ParamFile.TryParse(text, out var file, out var error))
            throw new FormatException($"{source}: {error}");
        try
        {
            var reader = new ParamReader(file);
            var entries = MaterialNames(reader.Keys).Select(name => ReadEntry(reader, name)).ToArray();
            reader.EnsureAllRead();
            return entries;
        }
        catch (FormatException e)
        {
            throw new FormatException($"{source}: {e.Message}", e);
        }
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
        var shadingText = reader.GetString(prefix + "shading");
        if (!TryParseShading(shadingText, out var shading))
            throw new FormatException($"{prefix}shading must be palette or lit, not '{shadingText}'");
        var kindText = reader.GetString(prefix + "emissive_kind");
        if (!TryParseEmissiveKind(kindText, out var kind))
            throw new FormatException($"{prefix}emissive_kind must be lamp or sky, not '{kindText}'");
        return new MaterialEntry(name, reader.GetString(prefix + "row"), reader.GetString(prefix + "row2"), weight, t, a, emissive, average, emissiveColor, aoSmall, wetness, rainDry) { Shading = shading, EmissiveKind = kind, Hatch = hatch, HatchAlongU = along == "u", Specular = specular, Roughness = roughness, BrushLight = brushLight };
    }

    private static bool TryParseEmissiveKind(string text, out EmissiveKind kind)
    {
        kind = EmissiveKind.Lamp;
        if (text == "sky")
            kind = EmissiveKind.Sky;
        return text is "lamp" or "sky";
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
    public static string Write(IEnumerable<MaterialEntry> entries)
    {
        var writer = new ParamWriter();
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
            if (entry.Specular != 0f)
                writer.Set(prefix + "specular", entry.Specular);
            if (entry.Roughness != MaterialEntry.DefaultRoughness)
                writer.Set(prefix + "roughness", entry.Roughness);
            if (entry.BrushLight != 0f)
                writer.Set(prefix + "brush_light", entry.BrushLight);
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
    public static IReadOnlyList<MaterialEntry> Import(Scene scene, ParamFile? existing, Palette palette, TextWriter log)
    {
        var entries = new SortedDictionary<string, MaterialEntry>(StringComparer.Ordinal);
        foreach (var material in scene.Materials.Where(IsFileMaterial))
        {
            if (entries.ContainsKey(material.Name))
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
        if (existing.TryGetFloat(prefix + "specular", out var specular))
            entry = entry with { Specular = Math.Clamp(specular, 0f, MaterialEntry.MaxSpecular) };
        if (existing.TryGetFloat(prefix + "roughness", out var roughness))
            entry = entry with { Roughness = Math.Clamp(roughness, MaterialEntry.MinRoughness, 1f) };
        if (existing.TryGetFloat(prefix + "brush_light", out var brushLight))
            entry = entry with { BrushLight = Math.Clamp(brushLight, 0f, MaterialEntry.MaxBrushLight) };
        return entry;
    }

    /// <summary>
    /// Applies the mapping to the scene's materials (row names resolved in <paramref name="palette"/>). Every glTF material
    /// needs exactly one entry and every entry a material; unknown rows are errors (a lit material may have row "none").
    /// Throws <see cref="FormatException"/>.
    /// </summary>
    /// <param name="allowGaps">A material without an entry shows as a new import would, and entries without a material are ignored (editor, between edits).</param>
    /// <param name="owner">Only the materials this scene file placed (<see cref="Scene.MaterialFiles"/>); null = all of the scene.</param>
    public static void Apply(Scene scene, IReadOnlyList<MaterialEntry> entries, Palette palette, string source, bool allowGaps = false, string? owner = null)
    {
        var byName = new Dictionary<string, MaterialEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
            byName[entry.Name] = entry;
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < scene.Materials.Count; i++)
        {
            var material = scene.Materials[i];
            if (!IsFileMaterial(material) || !IsOwned(scene, i, owner))
                continue;
            if (!byName.TryGetValue(material.Name, out var entry) && allowGaps)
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
                Specular = entry.Specular,
                Roughness = entry.Roughness,
                BrushLight = entry.BrushLight,
            };
        }
        var extra = byName.Keys.Where(name => !used.Contains(name)).Order(StringComparer.Ordinal).ToArray();
        if (extra.Length > 0 && !allowGaps)
            throw new FormatException($"{source}: entries for materials that are not in scene '{scene.Name}': {string.Join(", ", extra)}");
    }

    /// <summary>
    /// Applies <see cref="PathFor"/>(<paramref name="scenePath"/>) when it exists and chains its bytes into
    /// <see cref="Scene.SourceHash"/> (read once); returns its path or null.
    /// </summary>
    public static string? ApplyIfPresent(Scene scene, string scenePath, Palette palette, bool allowGaps = false)
    {
        var path = PathFor(scenePath);
        if (!File.Exists(path))
            return null;
        var bytes = File.ReadAllBytes(path);
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true);
        Apply(scene, Parse(reader.ReadToEnd(), path), palette, path, allowGaps);
        scene.AppendSource(bytes);
        return path;
    }

    /// <summary>Materials that come from the scene file (not the engine's fallback for meshes without a material).</summary>
    private static bool IsFileMaterial(Material material) => !material.IsEngineDefault;
}
