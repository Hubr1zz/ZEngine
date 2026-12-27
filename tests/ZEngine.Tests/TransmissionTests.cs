using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Streaming;
using Xunit.Abstractions;

namespace ZEngine.Tests;

/// <summary>Light through thin things (docs/薄片透光.md) without a device: the keys of .materials and .dressing.</summary>
public sealed class TransmissionTests : IDisposable
{
    private static readonly MaterialEntry Petal = new("Petal", "leaf", MaterialEntry.NoRow, 0f, 0f, 0f, false, Vector3.One, Vector3.One);

    private readonly RainWorldFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void KeysAreOptionalAndKeptByImport()
    {
        var plain = MaterialsFile.Write([Petal]);
        Assert.DoesNotContain("transmission", plain);
        Assert.Equal((0f, MaterialEntry.NoRow, 0.02f), Of(MaterialsFile.Parse(plain, "test")[0]));

        var text = MaterialsFile.Write([Petal with { Transmission = 0.75f, TransmissionRow = "root", TransmissionDepth = 0.05f }]);
        var read = MaterialsFile.Parse(text, "test");
        Assert.Equal((0.75f, "root", 0.05f), Of(read[0]));
        Assert.Equal(text, MaterialsFile.Write(read));

        var scene = new Scene("test");
        scene.Materials.Add(new Material("Petal", 0, 0f, Vector3.One, false));
        MaterialsFile.Apply(scene, read, StreamedView.Colours, "test");
        Assert.Equal(0.75f, scene.Materials[0].Transmission);
        Assert.Equal((uint)StreamedView.Colours.FindRow("root")!.Index, scene.Materials[0].TransmissionRow);
        Assert.Equal(0.05f, scene.Materials[0].TransmissionDepth);
        MaterialsFile.Apply(scene, [Petal], StreamedView.Colours, "test");
        Assert.Equal((0f, GpuMaterial.NoRow), (scene.Materials[0].Transmission, scene.Materials[0].TransmissionRow));

        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        Assert.Equal((0.75f, "root", 0.05f), Of(MaterialsFile.Import(scene, file, StreamedView.Colours, new StringWriter())[0]));

        static (float, string, float) Of(MaterialEntry entry) => (entry.Transmission, entry.TransmissionRow, entry.TransmissionDepth);
    }

    [Theory]
    [InlineData("transmission = -1")]
    [InlineData("transmission = 5")]
    [InlineData("transmission_depth = 2")]
    [InlineData("brush_light = 1")]
    public void WrongValuesAreErrors(string line)
    {
        var text = MaterialsFile.Write([Petal]) + (line.StartsWith("brush", StringComparison.Ordinal) ? "material.Petal.transmission = 1\n" : "") + "material.Petal." + line + "\n";
        Assert.Contains("transmission", Assert.Throws<FormatException>(() => MaterialsFile.Parse(text, "test")).Message);
    }

    [Fact]
    public void AnUnknownRowIsAnError()
    {
        var scene = new Scene("test");
        scene.Materials.Add(new Material("Petal", 0, 0f, Vector3.One, false));
        Assert.Contains("transmission_row", Assert.Throws<FormatException>(() => MaterialsFile.Apply(scene, [Petal with { TransmissionRow = "nowhere" }], StreamedView.Colours, "test")).Message);
    }

    /// <summary>The cards of a streamed world get their values from the cache when the world is opened again.</summary>
    [Fact]
    public void DressingKeepsTheKeysThroughTheStreamCache()
    {
        var path = _folder.PathOf("yard.dressing");
        File.WriteAllText(path, DressingText.Head() + TransmissionScenes.CardKeys + DressingText.Cross("fern.0001", Vector3.Zero));
        var yard = RainWorldFolder.Region("yard", new Vector3(0f, 5f, 0f), new Vector3(40f, 20f, 40f)) + DressingText.Entity("yard_dressing", path);
        for (var i = 0; i < 2; i++)
        {
            using var log = new StringWriter();
            var world = _folder.Open(null, log, ("yard", yard));
            Assert.Contains(i == 0 ? "1 region(s) derived" : "0 region(s) derived", log.ToString());
            var material = Assert.Single(world.Regions.SelectMany(region => region.Index.Dressing?.Materials ?? []));
            Assert.Equal((2f, "root", 0.03f), (material.Transmission, material.TransmissionRow, material.TransmissionDepth));
        }
    }
}

internal static class TransmissionScenes
{
    public const string CardKeys = "material.leaf.transmission = 2\nmaterial.leaf.transmission_depth = 0.03\nmaterial.leaf.transmission_row = root\n";
}

/// <summary>Light through thin things, as drawn: an upright sheet between the camera and a light.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class TransmissionGpuTests(ITestOutputHelper output) : IDisposable
{
    private const int Size = 64;

    private static readonly Vector3 _albedo = new(0.3f, 0.6f, 0.2f);

    /// <summary>From behind the sheet toward the camera, a little from the side.</summary>
    private static readonly Vector3 _fromBehind = Vector3.Normalize(new Vector3(0.3f, -0.2f, 1f));

    private static readonly PaletteRow _own = Row("own", 0, new Vector3(0.05f, 0.1f, 0.1f), new Vector3(0.5f, 0.7f, 0.6f));
    private static readonly PaletteRow _behind = Row("behind", 1, new Vector3(0.2f, 0.1f, 0f), new Vector3(1f, 0.9f, 0.2f));

    private readonly RainWorldFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static PaletteRow Row(string name, int index, Vector3 dark, Vector3 light) => new(name, index, false, [new PaletteStop(0f, dark), new PaletteStop(1f, light)], light, 0, 0f);

    private static RenderSettings Settings() => new() { BloomEnabled = false, FogEnabled = false, TaaEnabled = false, ProbeEnabled = false };

    private static Material Thin(ShadingModel shading, float transmission = 1f) => new("sheet", 0, 0f, _albedo, false) { Shading = shading, Transmission = transmission, DoubleSided = true };

    /// <summary>A 2 m square at z = 0 facing the camera at (0, 0, 3).</summary>
    private static Mesh Sheet(string name = "sheet") => Mesh.Create(name, [new(-1f, -1f, 0f), new(1f, -1f, 0f), new(1f, 1f, 0f), new(-1f, 1f, 0f)], [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ], [new(0f, 1f), new(1f, 1f), new(1f, 0f), new(0f, 0f)], null, null, [0, 1, 2, 0, 2, 3]);

    private static Mesh Slab(float thickness) => BuiltinScenes.Box("slab", new Vector3(-1f, -1f, -thickness), new Vector3(1f, 1f, 0f));

    private static Light Sun(float intensity = 2f) => new(LightType.Directional, Vector3.Zero, _fromBehind, new Vector3(1f, 0.9f, 0.7f), intensity, 0f, 0f, 0f);

    private static Scene Build(Material material, Mesh mesh, Light light, float wallAt = 0f)
    {
        var scene = new Scene("transmission") { Camera = new CameraPose(new Vector3(0f, 0f, 3f), 0f, 0f) };
        scene.PaletteOpen = scene.PaletteClosed = new Palette("test", [_own, _behind]);
        scene.Materials.Add(material);
        scene.Meshes.Add(mesh);
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(_albedo, 1f), 0));
        if (wallAt != 0f)
        {
            scene.Materials.Add(new Material("wall", 0, 0f, _albedo, false));
            scene.Meshes.Add(BuiltinScenes.Box("wall", new Vector3(-4f, -4f, wallAt - 0.2f), new Vector3(4f, 4f, wallAt)));
            scene.Instances.Add(new MeshInstance(1, Matrix4x4.Identity, new Vector4(_albedo, 1f), 1));
        }
        scene.Lights.Add(light);
        return scene;
    }

    private static HeadlessResult Render(Scene scene, RenderSettings? settings = null)
    {
        var result = Headless.Render(scene, Size, Size, settings ?? Settings());
        Assert.Equal(0, result.GpuErrors);
        return result;
    }

    private static Vector3 At(HeadlessResult result, int x = Size / 2, int y = Size / 2)
    {
        var i = (y * Size + x) * 4;
        return new Vector3(result.Pixels[i], result.Pixels[i + 1], result.Pixels[i + 2]);
    }

    private static void AssertClose((byte R, byte G, byte B) expected, Vector3 actual)
    {
        var off = Vector3.Abs(new Vector3(expected.R, expected.G, expected.B) - actual);
        Assert.True(MathF.Max(off.X, MathF.Max(off.Y, off.Z)) <= 3f, $"expected {expected}, got {actual}");
    }

    private static Vector3 Ambient(RenderSettings settings) => new(ColorMath.Luminance(settings.Ambient));

    /// <summary>Lit material: the picture is what ShadingMath says, at two strengths, and brighter than without.</summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(0.5f)]
    [InlineData(1.5f)]
    public void LitMatchesTheCpuMirror(float transmission)
    {
        var settings = Settings();
        var sun = Sun();
        var through = sun.Color * (sun.Intensity * settings.Exposure * ShadingMath.Transmitted(Vector3.Dot(Vector3.UnitZ, -_fromBehind), transmission, 1f));
        var expected = ColorMath.ToDisplay(ShadingMath.Lit(_albedo, through + Ambient(settings), settings.PaletteLightScale));
        AssertClose(expected, At(Render(Build(Thin(ShadingModel.Lit, transmission), Sheet(), sun), settings)));
    }

    /// <summary>Palette material: the light moves the palette position; with transmission_row its share takes the color of that row.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PaletteMatchesTheCpuMirror(bool withRow)
    {
        var settings = Settings();
        var sun = Sun(1f);
        var through = ColorMath.Luminance(sun.Color) * settings.Exposure * ShadingMath.Transmitted(-_fromBehind.Z, 1f, 1f);
        var amount = through + Ambient(settings).X;
        var x = 1f - MathF.Exp(-amount * settings.PaletteLightScale);
        x = x * x * (3f - 2f * x);
        var lab = _own.SampleOkLab(x);
        if (withRow)
            lab = ShadingMath.TransmittedColor(lab, _behind.SampleOkLab(x), Vector3.Zero, ShadingMath.TransmittedShare(through, amount));
        var material = Thin(ShadingModel.Palette) with { TransmissionRow = withRow ? 1u : GpuMaterial.NoRow };
        AssertClose(ColorMath.ToDisplay(OkLab.GamutClip(lab)), At(Render(Build(material, Sheet(), sun), settings)));
    }

    /// <summary>The lit side stays as it was, whatever comes through on the other.</summary>
    [Theory]
    [InlineData(ShadingModel.Lit)]
    [InlineData(ShadingModel.Palette)]
    public void TheSideFacingTheLightIsUnchanged(ShadingModel shading)
    {
        var sun = Sun() with { Direction = _fromBehind with { Z = -_fromBehind.Z } };
        var off = Render(Build(Thin(shading, 0f), Sheet(), sun));
        Assert.Equal(off.Pixels, Render(Build(Thin(shading) with { TransmissionRow = 1u }, Sheet(), sun)).Pixels);
        Assert.True(At(off).Y > 60f);
    }

    /// <summary>Row and depth do nothing on their own.</summary>
    [Fact]
    public void WithoutStrengthNothingChanges()
    {
        foreach (var shading in (ShadingModel[])[ShadingModel.Lit, ShadingModel.Palette])
            Assert.Equal(Render(Build(Thin(shading, 0f), Sheet(), Sun())).Pixels, Render(Build(Thin(shading, 0f) with { TransmissionRow = 1u, TransmissionDepth = 1f }, Sheet(), Sun())).Pixels);
    }

    public static TheoryData<string> Lights => new("sun", "spot", "point");

    private static Light Of(string kind) => kind switch
    {
        "sun" => Sun(),
        "spot" => new Light(LightType.Spot, -4f * _fromBehind, _fromBehind, Vector3.One, 60f, 20f, 0.5f, 0.7f),
        _ => new Light(LightType.Point, -4f * _fromBehind, Vector3.UnitZ, Vector3.One, 60f, 20f, 0f, 0f),
    };

    /// <summary>Every kind of light: a sheet and a 5 mm cloth let it through, a wall behind them and a body of half a meter do not.</summary>
    [Theory]
    [MemberData(nameof(Lights))]
    public void OnlyThinThingsInTheOpenLetLightThrough(string kind)
    {
        foreach (var shading in (ShadingModel[])[ShadingModel.Lit, ShadingModel.Palette])
        {
            var dark = At(Render(Build(Thin(shading, 0f), Sheet(), Of(kind)))).Y;
            var sheet = At(Render(Build(Thin(shading), Sheet(), Of(kind)))).Y;
            var cloth = At(Render(Build(Thin(shading), Slab(0.005f), Of(kind)))).Y;
            var body = At(Render(Build(Thin(shading), Slab(0.5f), Of(kind)))).Y;
            var walled = At(Render(Build(Thin(shading), Sheet(), Of(kind), -0.5f))).Y;
            output.WriteLine($"{kind} {shading}: dark {dark}, sheet {sheet}, cloth {cloth}, body {body}, behind a wall {walled}");
            Assert.True(sheet > dark + 40f);
            Assert.InRange(cloth, sheet - 3f, sheet + 3f);
            Assert.InRange(body, dark - 1f, dark + 1f);
            Assert.InRange(walled, dark - 1f, dark + 1f);
        }
    }

    /// <summary>Ivy on a wall without thickness and a far spot outside: the shadow lookup must not jump over the wall. Without the wall all of the leaf is lit.</summary>
    [Fact]
    public void AFarLightDoesNotLeakThroughTheWallBehindALeaf()
    {
        var spot = new Light(LightType.Spot, -12f * _fromBehind, _fromBehind, Vector3.One, 600f, 40f, 0.3f, 0.4f);
        var dark = At(Render(Build(Thin(ShadingModel.Lit, 0f), Sheet(), spot)));
        var open = Render(Build(Thin(ShadingModel.Lit), Sheet(), spot));
        var scene = Build(Thin(ShadingModel.Lit), Sheet(), spot);
        scene.Materials.Add(new Material("wall", 0, 0f, _albedo, false));
        scene.Meshes.Add(Sheet("wall"));
        scene.Instances.Add(new MeshInstance(1, Matrix4x4.CreateScale(4f) * Matrix4x4.CreateTranslation(0f, 0f, -0.04f), new Vector4(_albedo, 1f), 1));
        Assert.Equal(dark, At(Render(scene)));
        for (var x = Size / 2 - 12; x <= Size / 2 + 12; x += 4)
            Assert.InRange(At(open, x, Size / 2 + x % 5).Y, dark.Y + 40f, 255f);
    }

    /// <summary>The dye of a light (light.tint) comes through with it.</summary>
    [Fact]
    public void TheTintOfTheLightComesThrough()
    {
        var red = Sun(0.5f) with { Color = new Vector3(1f, 0.1f, 0.1f) };
        var plain = At(Render(Build(Thin(ShadingModel.Palette), Sheet(), red)));
        var dyed = At(Render(Build(Thin(ShadingModel.Palette), Sheet(), red with { Tint = 0.5f })));
        Assert.True(dyed.X > plain.X + 60f && dyed.Z < plain.Z + 30f, $"{plain} -> {dyed}");
    }

    /// <summary>The alpha of the base color texture: left half leaf, right half stem.</summary>
    [Fact]
    public void TheAlphaOfTheTextureTellsLeafFromStem()
    {
        foreach (var shading in (ShadingModel[])[ShadingModel.Lit, ShadingModel.Palette])
        {
            var pictures = new List<HeadlessResult>();
            foreach (var transmission in (float[])[0f, 1f])
            {
                var scene = Build(Thin(shading, transmission) with { BaseColorTexture = 0, T = 0.5f }, Sheet(), Sun());
                scene.Textures.Add(TextureImage.FromRgba("half", [.. Enumerable.Range(0, 64).SelectMany(i => new byte[] { 255, 255, 255, (byte)(i % 8 < 4 ? 255 : 0) })], 8, 8, true));
                pictures.Add(Render(scene));
            }
            var (left, right) = (Size / 2 - 10, Size / 2 + 10);
            Assert.True(At(pictures[1], left).Y > At(pictures[0], left).Y + 40f);
            Assert.Equal(At(pictures[0], right), At(pictures[1], right));
        }
    }

    /// <summary>A coarser level of a model lets the same light through.</summary>
    [Fact]
    public void LevelsOfDetailLookTheSame()
    {
        var pictures = new List<byte[]>();
        for (var level = 0; level < 2; level++)
        {
            var settings = Settings();
            settings.Lod = new MeshLodSettings { Force = level };
            pictures.Add(Render(Build(Thin(ShadingModel.Palette) with { TransmissionRow = 1u }, LodModels.With(Sheet(), Sheet("sheet 1")), Sun()), settings).Pixels);
        }
        Assert.Equal(pictures[0], pictures[1]);
        Assert.NotEqual(pictures[0], Render(Build(Thin(ShadingModel.Palette, 0f), Sheet(), Sun())).Pixels);
    }

    /// <summary>Cards as one scene and streamed: both get brighter against the sun, by the same amount.</summary>
    [Fact]
    public void CardsLetLightThroughAlsoInAStreamedWorld()
    {
        var means = new List<(float Single, float Streamed)>();
        var shown = new List<(string, byte[])>();
        foreach (var keys in (string[])["", TransmissionScenes.CardKeys])
        {
            var path = _folder.PathOf($"yard{means.Count}.dressing");
            var text = DressingText.Head() + keys;
            for (var i = 0; i < 12; i++)
                text += DressingText.Cross($"fern.{i:00}", new Vector3(i % 6 * 0.5f - 1.25f, 0f, i / 6 * 0.6f));
            File.WriteAllText(path, text);
            var source = RainWorldFolder.Region("yard", new Vector3(0f, 5f, 0f), new Vector3(40f, 20f, 40f)) + RainWorldFolder.Box("ground", new Vector3(0f, -0.1f, 0f), new Vector3(10f, 0.2f, 10f)) + DressingText.Entity("yard_dressing", path) + DressingText.Sun;
            // The sun of DressingText shines toward its -z axis turned by the rotation; look against it.
            var scene = SceneLoader.Load(TestScenes.Compose(source), TestRepo.Root, TextWriter.Null);
            scene.PaletteOpen = scene.PaletteClosed = StreamedView.Colours;
            DressingFile.ApplyIfPresent(scene, "test.scene", StreamedView.Colours, TextWriter.Null);
            var toSun = -scene.Lights[0].Direction;
            var flat = Vector3.Normalize(toSun with { Y = 0f });
            var eye = new Vector3(0f, 0.5f, 0.3f) - flat * 3f;
            var (yaw, pitch) = MathUtil.YawPitchFromForward(flat);
            var camera = new CameraPose(eye, yaw, pitch);
            var settings = Settings();
            settings.WindStrength = 0f;
            var single = Headless.Render(scene, 320, 180, settings, camera, log: TextWriter.Null);
            using var queue = new LoadQueue();
            using var log = new StringWriter();
            var world = new WorldPresentation(_folder.Open(null, log, ($"yard{means.Count}", source)), StreamedView.Colours, queue, true, log, true);
            world.Scene.PaletteOpen = world.Scene.PaletteClosed = StreamedView.Colours;
            var streamed = Headless.Render(world.Scene, 320, 180, settings, camera, log: TextWriter.Null);
            Assert.Equal((0, 0), (single.GpuErrors, streamed.GpuErrors));
            shown.Add(($"single{means.Count}", single.Pixels));
            means.Add((Mean(single), Mean(streamed)));
        }
        output.WriteLine($"mean brightness without {means[0]}, with {means[1]}");
        StreamedView.Save("transmission_cards", [.. shown]);
        Assert.True(means[1].Single > means[0].Single + 1f);
        Assert.InRange(means[1].Streamed - means[0].Streamed, (means[1].Single - means[0].Single) * 0.9f, (means[1].Single - means[0].Single) * 1.1f);

        static float Mean(HeadlessResult result) => (float)result.Pixels.Where((_, i) => i % 4 == 1).Average(value => value);
    }

    /// <summary>Grass takes the keys of its material field_grass; only the blades change.</summary>
    [Fact]
    public void GrassLetsLightThrough()
    {
        var pictures = new List<HeadlessResult>();
        foreach (var transmission in (float[])[0f, 2f])
        {
            var scene = GrassTests.LoadMeadow();
            var index = scene.Materials.FindIndex(material => material.Name == FieldScene.GrassMaterial);
            scene.Materials[index] = scene.Materials[index] with { Transmission = transmission };
            var eye = new Vector3(0f, scene.Field!.Sample(0f, 0f) + 0.6f, 0f);
            var toSun = -scene.Lights.First(light => light.Type == LightType.Directional).Direction;
            var (yaw, _) = MathUtil.YawPitchFromForward(toSun);
            var settings = Settings();
            settings.WindStrength = 0f;
            // The sun of the meadow has a physical strength (meadow.params).
            settings.Exposure = 0.01f;
            settings.PaletteLightScale = 0.1f;
            pictures.Add(Headless.Render(scene, 320, 180, settings, new CameraPose(eye, yaw, -0.15f), 3, log: TextWriter.Null));
            StreamedView.Save("transmission_grass", ($"{transmission}", pictures[^1].Pixels));
            Assert.Equal(0, pictures[^1].GpuErrors);
        }
        var brighter = Enumerable.Range(0, pictures[0].Pixels.Length / 4).Count(i => pictures[1].Pixels[i * 4 + 1] > pictures[0].Pixels[i * 4 + 1] + 4);
        output.WriteLine($"{brighter} of {pictures[0].Pixels.Length / 4} pixels brighter");
        Assert.True(brighter > 500);
    }
}
