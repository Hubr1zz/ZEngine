using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>OKLab, palette and material mapping files, palette bake (CPU side of D21/D22).</summary>
public sealed class PaletteTests
{
    private const string Palette1 = """
        # ZEngine palette. Format: see src/ZEngine.Render/Palette/PaletteFile.cs header comment
        palette.name = test.open
        row.moss.edge = 385705
        row.moss.index = 16
        row.moss.ramp.dither = 0.04
        row.moss.ramp.steps = 3
        row.moss.secondary = 1
        row.moss.stop.0.color = 1A2A20
        row.moss.stop.0.pos = 0
        row.moss.stop_count = 1
        row.wall.edge = 59534C
        row.wall.index = 0
        row.wall.ramp.dither = 0
        row.wall.ramp.steps = 0
        row.wall.secondary = 0
        row.wall.stop.0.color = 212929
        row.wall.stop.0.pos = 0
        row.wall.stop.1.color = 58544E
        row.wall.stop.1.pos = 0.5
        row.wall.stop.2.color = 7C7567
        row.wall.stop.2.pos = 1
        row.wall.stop_count = 3

        """;

    private const string Materials1 = """
        # ZEngine materials. Format: see src/ZEngine.Render/Palette/MaterialsFile.cs header comment
        material.Floor.a = 0
        material.Floor.ao_small = 1
        material.Floor.avg_color = 3A3D3E
        material.Floor.emissive = 0
        material.Floor.emissive_color = 3A3D3E
        material.Floor.emissive_kind = lamp
        material.Floor.row = wall
        material.Floor.row2 = moss
        material.Floor.row2_weight = 0.25
        material.Floor.shading = palette
        material.Floor.t = 0
        material.Floor.wetness = 0.35
        material.Lamp.a = 0.5
        material.Lamp.ao_small = 1
        material.Lamp.avg_color = EAA758
        material.Lamp.emissive = 1
        material.Lamp.emissive_color = FFD080
        material.Lamp.emissive_kind = lamp
        material.Lamp.row = wall
        material.Lamp.row2 = none
        material.Lamp.row2_weight = 0
        material.Lamp.shading = palette
        material.Lamp.t = 1
        material.Lamp.wetness = 0

        """;

    [Fact]
    public void OkLabRoundTripsRandomColors()
    {
        var random = new Random(20261216);
        for (var i = 0; i < 1000; i++)
        {
            var color = new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle());
            var back = OkLab.ToLinearSrgb(OkLab.FromLinearSrgb(color));
            var error = Vector3.Abs(back - color);
            Assert.True(MathF.Max(error.X, MathF.Max(error.Y, error.Z)) < 1e-5f, $"{color} -> {back}");
        }
    }

    [Fact]
    public void GamutClipStaysInRangeAndKeepsLightness()
    {
        var random = new Random(7);
        for (var i = 0; i < 1000; i++)
        {
            var lab = new Vector3(0.05f + 0.9f * random.NextSingle(), random.NextSingle() * 0.8f - 0.4f, random.NextSingle() * 0.8f - 0.4f);
            var rgb = OkLab.GamutClip(lab);
            Assert.True(rgb.X is >= 0f and <= 1f && rgb.Y is >= 0f and <= 1f && rgb.Z is >= 0f and <= 1f, $"{lab} -> {rgb}");
            Assert.True(MathF.Abs(OkLab.FromLinearSrgb(rgb).X - lab.X) < 1e-3f, $"lightness of {lab} changed: {OkLab.FromLinearSrgb(rgb)}");
        }
    }

    [Fact]
    public void HexColorsRoundTrip()
    {
        Assert.True(OkLab.TryParseHex("336699", out var color));
        Assert.Equal("336699", OkLab.FormatHex(color));
        Assert.False(OkLab.TryParseHex("#336699", out _));
        Assert.False(OkLab.TryParseHex("33669G", out _));
    }

    [Fact]
    public void PaletteFileRoundTripsByteForByte()
    {
        var text = Normalize(Palette1);
        var palette = PaletteFile.Parse(text, "test");
        Assert.Equal("test.open", palette.Name);
        Assert.Equal([0, 16], palette.Rows.Select(row => row.Index));
        Assert.True(palette.FindRow("moss")!.Secondary);
        Assert.Equal(text, PaletteFile.Write(palette));
    }

    [Theory]
    [InlineData("row.wall.edge = 59534C\n", "", "row.wall.edge")]
    [InlineData("row.wall.edge = 59534C\n", "row.wall.edge = 59534C\nrow.wall.extra = 1\n", "row.wall.extra")]
    [InlineData("row.wall.edge = 59534C\n", "row.wall.edge = 59534G\n", "row.wall.edge")]
    [InlineData("row.wall.edge = 59534C\n", "row.wall.edge = #59534C\n", "row.wall.edge")]
    [InlineData("row.wall.ramp.steps = 0\n", "row.wall.ramp.steps = 1\n", "row.wall.ramp.steps")]
    [InlineData("row.moss.index = 16\n", "row.moss.index = 0\n", "index 0")]
    public void PaletteFileRejectsBrokenText(string original, string replacement, string expected)
    {
        var text = Normalize(Palette1).Replace(original, replacement);
        var error = Assert.Throws<FormatException>(() => PaletteFile.Parse(text, "test.palette"));
        Assert.Contains("test.palette", error.Message);
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void RepositoryPalettesAndMaterialsRoundTrip()
    {
        var assets = Path.Combine(RepoRoot(), "testbed", "assets");
        foreach (var name in (ReadOnlySpan<string>)["a2_shaft.open.palette", "a2_shaft.closed.palette", "coal_ceramic.open.palette", "coal_ceramic.closed.palette"])
        {
            var text = File.ReadAllText(Path.Combine(assets, "palettes", name));
            Assert.Equal(text, PaletteFile.Write(PaletteFile.Parse(text, name)));
        }
        var materials = File.ReadAllText(Path.Combine(assets, "a2_shaft.materials"));
        Assert.Equal(materials, MaterialsFile.Write(MaterialsFile.Parse(materials, "a2_shaft.materials")));
    }

    [Fact]
    public void ClosedPaletteIsDarkerAndCooler()
    {
        var open = PaletteFile.Parse(Normalize(Palette1), "test");
        var closed = PaletteFile.Derive(open, "test.closed", -0.08f, -0.015f);
        var before = OkLab.FromLinearSrgb(OkLab.SrgbToLinear(open.FindRow("wall")!.Stops[1].Srgb));
        var after = OkLab.FromLinearSrgb(OkLab.SrgbToLinear(closed.FindRow("wall")!.Stops[1].Srgb));
        Assert.Equal(-0.08f, after.X - before.X, 2);
        Assert.Equal(-0.015f, after.Z - before.Z, 2);
    }

    [Fact]
    public void BakeInterpolatesInOkLabAndMarksUndefinedRowsMagenta()
    {
        var palette = PaletteFile.Parse(Normalize(Palette1), "test");
        var texels = new Half[PaletteBaker.TexelsPerLayer * 4];
        var rows = new GpuPaletteRow[Palette.MaxRows];
        PaletteBaker.BakeLayer(palette, texels, rows);
        var wall = palette.FindRow("wall")!;
        var stops = wall.StopsOkLab();
        Assert.Equal(stops[0].X, (float)texels[0], 2);
        Assert.Equal(stops[2].X, (float)texels[255 * 4], 2);
        var middle = wall.SampleOkLab(0.25f);
        Assert.Equal(Vector3.Lerp(stops[0], stops[1], 0.5f).X, middle.X, 4);
        Assert.Equal(1u, rows[0].Defined);
        Assert.Equal(0u, rows[1].Defined);
        Assert.Equal(PaletteBaker.Magenta.X, (float)texels[1 * PaletteBaker.Width * 4], 2);
        Assert.Equal(3u, rows[16].Steps);
    }

    [Fact]
    public void MaterialsFileRoundTripsAndApplies()
    {
        var text = Normalize(Materials1);
        var entries = MaterialsFile.Parse(text, "test");
        Assert.Equal(text, MaterialsFile.Write(entries));

        var palette = PaletteFile.Parse(Normalize(Palette1), "test");
        var scene = SceneWith("Floor", "Lamp");
        MaterialsFile.Apply(scene, entries, palette, "test");
        var floor = scene.Materials[0];
        Assert.Equal(0u, floor.PaletteRow);
        Assert.Equal(16u, floor.SecondaryRow);
        Assert.Equal(0.25f, floor.SecondaryWeight);
        Assert.Equal(0.35f, floor.Wetness);
        var lamp = scene.Materials[1];
        Assert.True(lamp.Emissive);
        Assert.Equal(1f, lamp.T);
        Assert.Equal(0.5f, lamp.CoeffA);
        Assert.Equal(OkLab.SrgbToLinear(new Vector3(1f, 208f / 255f, 128f / 255f)), lamp.EmissiveColor);
    }

    [Theory]
    [InlineData("material.Lamp.t = 1\n", "", "material.Lamp.t")]
    [InlineData("material.Lamp.t = 1\n", "material.Lamp.t = 1\nmaterial.Lamp.extra = 1\n", "material.Lamp.extra")]
    [InlineData("material.Lamp.avg_color = EAA758\n", "material.Lamp.avg_color = red\n", "material.Lamp.avg_color")]
    [InlineData("material.Lamp.emissive_color = FFD080\n", "", "material.Lamp.emissive_color")]
    [InlineData("material.Lamp.emissive_color = FFD080\n", "material.Lamp.emissive_color = #FFD080\n", "material.Lamp.emissive_color")]
    [InlineData("material.Lamp.wetness = 0\n", "material.Lamp.wetness = 1.5\n", "material.Lamp.wetness")]
    [InlineData("material.Lamp.shading = palette\n", "", "material.Lamp.shading")]
    [InlineData("material.Lamp.shading = palette\n", "material.Lamp.shading = pbr\n", "material.Lamp.shading")]
    [InlineData("material.Lamp.emissive_kind = lamp\n", "", "material.Lamp.emissive_kind")]
    [InlineData("material.Lamp.emissive_kind = lamp\n", "material.Lamp.emissive_kind = sun\n", "material.Lamp.emissive_kind")]
    public void MaterialsFileRejectsBrokenText(string original, string replacement, string expected)
    {
        var text = Normalize(Materials1).Replace(original, replacement);
        var error = Assert.Throws<FormatException>(() => MaterialsFile.Parse(text, "test.materials"));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void MaterialsApplyRejectsMissingExtraAndUnknownRows()
    {
        var palette = PaletteFile.Parse(Normalize(Palette1), "test");
        var entries = MaterialsFile.Parse(Normalize(Materials1), "test");
        Assert.Contains("no entry for material 'Wall'", Assert.Throws<FormatException>(() => MaterialsFile.Apply(SceneWith("Floor", "Lamp", "Wall"), entries, palette, "test")).Message);
        Assert.Contains("Lamp", Assert.Throws<FormatException>(() => MaterialsFile.Apply(SceneWith("Floor"), entries, palette, "test")).Message);
        var unknown = MaterialsFile.Parse(Normalize(Materials1).Replace("material.Floor.row = wall", "material.Floor.row = brick"), "test");
        Assert.Contains("no row 'brick'", Assert.Throws<FormatException>(() => MaterialsFile.Apply(SceneWith("Floor", "Lamp"), unknown, palette, "test")).Message);
    }

    /// <summary>D35: shading = lit round-trips, reaches the material and may leave the primary row out; palette may not.</summary>
    [Fact]
    public void LitShadingRoundTripsAndNeedsNoPrimaryRow()
    {
        var palette = PaletteFile.Parse(Normalize(Palette1), "test");
        var text = Normalize(Materials1).Replace("material.Floor.shading = palette", "material.Floor.shading = lit").Replace("material.Floor.row = wall", "material.Floor.row = none");
        var entries = MaterialsFile.Parse(text, "test");
        Assert.Equal(text, MaterialsFile.Write(entries));
        var scene = SceneWith("Floor", "Lamp");
        MaterialsFile.Apply(scene, entries, palette, "test");
        Assert.Equal(ShadingModel.Lit, scene.Materials[0].Shading);
        Assert.Equal(16u, scene.Materials[0].SecondaryRow);
        Assert.Equal(ShadingModel.Palette, scene.Materials[1].Shading);

        var noRow = MaterialsFile.Parse(Normalize(Materials1).Replace("material.Floor.row = wall", "material.Floor.row = none"), "test");
        Assert.Contains("no row 'none'", Assert.Throws<FormatException>(() => MaterialsFile.Apply(SceneWith("Floor", "Lamp"), noRow, palette, "test")).Message);

        Assert.True(ParamFile.TryParse(text, out var file, out _));
        Assert.Equal(ShadingModel.Lit, MaterialsFile.Import(SceneWith("Floor", "Lamp"), file, palette, TextWriter.Null)[0].Shading);
    }

    /// <summary>D24 / D35: emissive_kind = sky round-trips, reaches the material and survives an import; lamp is the default.</summary>
    [Fact]
    public void EmissiveKindRoundTripsAndDefaultsToLamp()
    {
        var palette = PaletteFile.Parse(Normalize(Palette1), "test");
        var text = Normalize(Materials1).Replace("material.Lamp.emissive_kind = lamp", "material.Lamp.emissive_kind = sky");
        var entries = MaterialsFile.Parse(text, "test");
        Assert.Equal(text, MaterialsFile.Write(entries));
        var scene = SceneWith("Floor", "Lamp");
        MaterialsFile.Apply(scene, entries, palette, "test");
        Assert.Equal(EmissiveKind.Lamp, scene.Materials[0].EmissiveKind);
        Assert.Equal(EmissiveKind.Sky, scene.Materials[1].EmissiveKind);

        Assert.True(ParamFile.TryParse(text.Replace("material.Floor.emissive_kind = lamp\n", ""), out var file, out _));
        var imported = MaterialsFile.Import(SceneWith("Floor", "Lamp"), file, palette, TextWriter.Null);
        Assert.Equal(EmissiveKind.Lamp, imported[0].EmissiveKind);
        Assert.Equal(EmissiveKind.Sky, imported[1].EmissiveKind);
    }

    /// <summary>D35 a: a = 0 is the D21 formula; a = 1, t = 1 is the texture color x the row's shading k.</summary>
    [Fact]
    public void CoefficientAPullsTowardTheShadedTextureColor()
    {
        var paletteLab = new Vector3(0.4f, 0.02f, -0.05f);
        var albedoLab = new Vector3(0.7f, 0.1f, 0.06f);
        var averageLab = new Vector3(0.6f, 0.03f, 0.02f);
        const float k = 0.5f;
        Assert.Equal(paletteLab + (albedoLab - averageLab) * 0.75f, ShadingMath.PaletteSurface(paletteLab, k, albedoLab, averageLab, 0f, 0.75f));
        var full = ShadingMath.PaletteSurface(paletteLab, k, albedoLab, averageLab, 1f, 1f);
        Assert.True((full - albedoLab * k).Length() < 1e-6f, $"a = 1, t = 1 gave {full}, expected {albedoLab * k}");
        Assert.Equal(0.5f, ShadingMath.RowLightRatio(0.4f, 0.8f));
        Assert.Equal(1f, ShadingMath.RowLightRatio(0.4f, 0f));
    }

    [Fact]
    public void ImportKeepsHandWrittenValuesAndRefreshesAverage()
    {
        var palette = PaletteFile.Parse(Normalize(Palette1), "test");
        var existing = Normalize(Materials1).Replace("material.Floor.row2_weight = 0.25\n", "").Replace("material.Floor.avg_color = 3A3D3E", "material.Floor.avg_color = 000000");
        Assert.True(ParamFile.TryParse(existing, out var file, out _));
        var scene = SceneWith("Floor", "Lamp", "New");
        var entries = MaterialsFile.Import(scene, file, palette, TextWriter.Null);
        Assert.Equal(["Floor", "Lamp", "New"], entries.Select(entry => entry.Name));
        var floor = entries[0];
        Assert.Equal("moss", floor.Row2);
        Assert.Equal(0f, floor.Row2Weight);
        Assert.Equal("808080", OkLab.FormatHex(floor.AverageSrgb));
        Assert.Equal(0.5f, entries[1].A);
        Assert.Equal("FFD080", OkLab.FormatHex(entries[1].EmissiveSrgb));
        Assert.Equal("wall", entries[2].Row);
        Assert.Equal("808080", OkLab.FormatHex(entries[2].EmissiveSrgb));
    }

    [Fact]
    public void SyncAddsNewMaterialsAndParksGoneOnesWithTheirValues()
    {
        var folder = Directory.CreateTempSubdirectory("zengine-materials-").FullName;
        try
        {
            var scenePath = Path.Combine(folder, "room.scene");
            var path = MaterialsFile.PathFor(scenePath);
            var original = Normalize(Materials1);
            File.WriteAllText(path, original);
            var palette = PaletteFile.Parse(Normalize(Palette1), "test");
            var scene = SceneWith("Floor", "Wall");
            scene.PaletteOpen = palette;
            Assert.Equal(["Wall"], MaterialsFile.Sync(scene, scenePath).Added);
            // Written beside the file and moved over it; nothing stays behind.
            Assert.Equal([path], Directory.GetFiles(folder));
            var text = File.ReadAllText(path);
            Assert.Contains("\nmaterial.Floor.row2_weight = 0.25\n", text);
            Assert.Contains("\n#~ material.Lamp.a = 0.5\n", text);
            MaterialsFile.Apply(scene, MaterialsFile.Load(path), palette, "test");
            Assert.Empty(MaterialsFile.Sync(scene, scenePath).Added);
            Assert.Equal(text, File.ReadAllText(path));

            // The lamp comes back with the values it had.
            Assert.Empty(MaterialsFile.Sync(SceneWith("Floor", "Lamp"), scenePath).Added);
            Assert.Equal(original, string.Concat(File.ReadAllLines(path).Where(line => !line.StartsWith("#~", StringComparison.Ordinal)).Select(line => line + "\n")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static Scene SceneWith(params string[] materials)
    {
        var scene = new Scene("test");
        foreach (var name in materials)
            scene.Materials.Add(new Material(name, 0, 0f, OkLab.SrgbToLinear(new Vector3(128f / 255f)), false));
        return scene;
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n");

    private static string RepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ZEngine.slnx")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("repository root (ZEngine.slnx) not found");
    }
}
