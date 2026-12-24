using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>D33 highlight of lit materials: the .materials keys.</summary>
public sealed class SpecularTests
{
    [Fact]
    public void KeysAreOptionalAndWrittenOnlyWhenSet()
    {
        var entry = new MaterialEntry("Iron", MaterialEntry.NoRow, MaterialEntry.NoRow, 0f, 0f, 0f, false, Vector3.One, Vector3.One) { Shading = ShadingModel.Lit };
        var plain = MaterialsFile.Write([entry]);
        Assert.DoesNotContain("specular", plain);
        Assert.DoesNotContain("roughness", plain);
        Assert.Equal(0f, MaterialsFile.Parse(plain, "test")[0].Specular);
        Assert.Equal(MaterialEntry.DefaultRoughness, MaterialsFile.Parse(plain, "test")[0].Roughness);

        var text = MaterialsFile.Write([entry with { Specular = 0.8f, Roughness = 0.25f }]);
        var read = MaterialsFile.Parse(text, "test");
        Assert.Equal(0.8f, read[0].Specular);
        Assert.Equal(0.25f, read[0].Roughness);
        Assert.Equal(text, MaterialsFile.Write(read));

        var scene = new Scene("test");
        scene.Materials.Add(new Material("Iron", 0, 0f, Vector3.One, false));
        MaterialsFile.Apply(scene, read, Palette.Default, "test");
        Assert.Equal(0.8f, scene.Materials[0].Specular);
        Assert.Equal(0.25f, scene.Materials[0].Roughness);
        // --import-materials keeps both.
        var imported = MaterialsFile.Import(scene, Params(text), Palette.Default, new StringWriter())[0];
        Assert.Equal((0.8f, 0.25f), (imported.Specular, imported.Roughness));
    }

    [Theory]
    [InlineData("specular = 0.8", "specular = -1", "specular")]
    [InlineData("specular = 0.8", "specular = 5", "specular")]
    [InlineData("roughness = 0.25", "roughness = 0", "roughness")]
    [InlineData("roughness = 0.25", "roughness = 1.5", "roughness")]
    public void ValuesOutOfRangeAreErrors(string good, string bad, string key)
    {
        var entry = new MaterialEntry("Iron", MaterialEntry.NoRow, MaterialEntry.NoRow, 0f, 0f, 0f, false, Vector3.One, Vector3.One) { Shading = ShadingModel.Lit, Specular = 0.8f, Roughness = 0.25f };
        var text = MaterialsFile.Write([entry]);
        Assert.Contains(good, text);
        Assert.Contains(key, Assert.Throws<FormatException>(() => MaterialsFile.Parse(text.Replace(good, bad), "test")).Message);
    }

    private static ParamFile Params(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        return file;
    }
}

[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class SpecularGpuTests
{
    private const int Size = 128;

    /// <summary>A lamp above a dark wall: the highlight lies between lamp and camera, so it moves along with the camera.</summary>
    [Fact]
    public void HighlightFollowsTheCamera()
    {
        var left = Shine(ShadingModel.Lit, -1f);
        var right = Shine(ShadingModel.Lit, 1f);
        Assert.InRange(left.X, -0.75f, -0.25f);
        Assert.InRange(right.X, 0.25f, 0.75f);
    }

    [Fact]
    public void PaletteMaterialsAndZeroStayAsTheyWere()
    {
        Assert.Equal(Render(ShadingModel.Palette, 0f, 0f), Render(ShadingModel.Palette, 1f, 0f));
        Assert.Equal(Render(ShadingModel.Lit, 0f, 0f, 0.1f), Render(ShadingModel.Lit, 0f, 0f, 1f));
    }

    /// <summary>World x of the brightest added light on the wall.</summary>
    private static Vector2 Shine(ShadingModel shading, float cameraX)
    {
        var plain = Render(shading, 0f, cameraX);
        var shiny = Render(shading, 1f, cameraX);
        var sum = Vector2.Zero;
        var total = 0f;
        for (var i = 0; i < plain.Length; i += 4)
        {
            Assert.True(shiny[i] >= plain[i] - 1);
            var added = MathF.Max(shiny[i] - plain[i] - 8, 0f);
            sum += new Vector2(i / 4 % Size, i / 4 / Size) * added;
            total += added;
        }
        Assert.True(total > 500f, $"no highlight ({total})");
        var ndc = (sum / total + new Vector2(0.5f)) / Size * 2f - Vector2.One;
        var halfWidth = 3f * MathF.Tan(MathF.PI / 6f);
        return new Vector2(cameraX + ndc.X * halfWidth, -ndc.Y * halfWidth);
    }

    private static byte[] Render(ShadingModel shading, float specular, float cameraX, float roughness = 0.3f)
    {
        var scene = new Scene("specular");
        var row = new PaletteRow("wall", 0, false, [new PaletteStop(0f, new Vector3(0.35f)), new PaletteStop(1f, new Vector3(0.9f))], new Vector3(0.6f), 0, 0f);
        scene.PaletteOpen = scene.PaletteClosed = new Palette("test", [row]);
        scene.Materials.Add(new Material("Wall", 0, 0f, new Vector3(0.1f), false) { Shading = shading, Specular = specular, Roughness = roughness });
        scene.Meshes.Add(BuiltinScenes.Box("wall", new Vector3(-5f, -5f, -0.2f), new Vector3(5f, 5f, 0f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(0.1f, 0.1f, 0.1f, 1f), 0));
        scene.Lights.Add(new Light(LightType.Point, new Vector3(0f, 0f, 3f), -Vector3.UnitZ, Vector3.One, 60f, 20f, 0f, 0f));
        scene.Camera = new CameraPose(new Vector3(cameraX, 0f, 3f), 0f, 0f);
        var settings = new RenderSettings { BloomEnabled = false, TaaEnabled = false, FogEnabled = false };
        var result = Headless.Render(scene, Size, Size, settings);
        Assert.Equal(0, result.GpuErrors);
        return result.Pixels;
    }
}
