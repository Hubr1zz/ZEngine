using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Painted band highlight of rough metal (brush_light.wgsl): the .materials key.</summary>
public sealed class BrushLightTests
{
    private static readonly MaterialEntry Iron = new("Iron", MaterialEntry.NoRow, MaterialEntry.NoRow, 0f, 0f, 0f, false, Vector3.One, Vector3.One) { Shading = ShadingModel.Lit };

    [Fact]
    public void KeyIsOptionalAndKeptByImport()
    {
        var plain = MaterialsFile.Write([Iron]);
        Assert.DoesNotContain("brush_light", plain);
        Assert.Equal(0f, MaterialsFile.Parse(plain, "test")[0].BrushLight);

        var text = MaterialsFile.Write([Iron with { BrushLight = 0.75f }]);
        var read = MaterialsFile.Parse(text, "test");
        Assert.Equal(0.75f, read[0].BrushLight);
        Assert.Equal(text, MaterialsFile.Write(read));

        var scene = new Scene("test");
        scene.Materials.Add(new Material("Iron", 0, 0f, Vector3.One, false));
        MaterialsFile.Apply(scene, read, Palette.Default, "test");
        Assert.Equal(0.75f, scene.Materials[0].BrushLight);
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        Assert.Equal(0.75f, MaterialsFile.Import(scene, file, Palette.Default, new StringWriter())[0].BrushLight);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("5")]
    public void ValuesOutOfRangeAreErrors(string bad)
    {
        var text = MaterialsFile.Write([Iron with { BrushLight = 0.75f }]).Replace("brush_light = 0.75", "brush_light = " + bad);
        Assert.Contains("brush_light", Assert.Throws<FormatException>(() => MaterialsFile.Parse(text, "test")).Message);
    }
}

[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class BrushLightGpuTests
{
    private const int Size = 128;

    [Fact]
    public void PaletteMaterialsStayAsTheyWere() => Assert.Equal(Render(ShadingModel.Palette, 0f, 0f), Render(ShadingModel.Palette, 1f, 0f));

    /// <summary>A lamp above a dark wall: the band lies between lamp and camera and is longer along one texture axis.</summary>
    [Fact]
    public void BandFollowsTheCameraAndIsStretched()
    {
        var (left, _) = Band(-1f);
        var (right, spread) = Band(1f);
        Assert.True(right - left > 0.3f, $"the band stays at {left}..{right}");
        Assert.True(MathF.Max(spread.X, spread.Y) > 1.3f * MathF.Min(spread.X, spread.Y), $"round highlight {spread}");
    }

    /// <summary>World x of the middle of the added light, and its standard deviation in pixels.</summary>
    private static (float X, Vector2 Spread) Band(float cameraX)
    {
        var plain = Render(ShadingModel.Lit, 0f, cameraX);
        var bright = Render(ShadingModel.Lit, 1f, cameraX);
        Vector2 sum = Vector2.Zero, squares = Vector2.Zero;
        var total = 0f;
        for (var i = 0; i < plain.Length; i += 4)
        {
            Assert.True(bright[i] >= plain[i] - 1);
            var added = MathF.Max(bright[i] - plain[i] - 40, 0f);
            var at = new Vector2(i / 4 % Size, i / 4 / Size);
            sum += at * added;
            squares += at * at * added;
            total += added;
        }
        Assert.True(total > 500f, $"no highlight ({total})");
        var middle = sum / total;
        var ndc = (middle.X + 0.5f) / Size * 2f - 1f;
        return (cameraX + ndc * 3f * MathF.Tan(MathF.PI / 6f), Vector2.SquareRoot(squares / total - middle * middle));
    }

    private static byte[] Render(ShadingModel shading, float brushLight, float cameraX)
    {
        var scene = new Scene("brush light");
        var row = new PaletteRow("wall", 0, false, [new PaletteStop(0f, new Vector3(0.35f)), new PaletteStop(1f, new Vector3(0.9f))], new Vector3(0.6f), 0, 0f);
        scene.PaletteOpen = scene.PaletteClosed = new Palette("test", [row]);
        scene.Materials.Add(new Material("Wall", 0, 0f, new Vector3(0.1f), false) { Shading = shading, BrushLight = brushLight });
        scene.Meshes.Add(BuiltinScenes.Box("wall", new Vector3(-5f, -5f, -0.2f), new Vector3(5f, 5f, 0f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(0.1f, 0.1f, 0.1f, 1f), 0));
        scene.Lights.Add(new Light(LightType.Point, new Vector3(0f, 0f, 3f), -Vector3.UnitZ, Vector3.One, 60f, 20f, 0f, 0f));
        scene.Camera = new CameraPose(new Vector3(cameraX, 0f, 3f), 0f, 0f);
        var result = Headless.Render(scene, Size, Size, new RenderSettings { BloomEnabled = false, TaaEnabled = false, FogEnabled = false });
        Assert.Equal(0, result.GpuErrors);
        return result.Pixels;
    }
}
