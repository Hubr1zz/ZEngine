using System.Numerics;
using System.Runtime.CompilerServices;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>The outline.* parameters: on by default, one set for plants, one for props and one for the rest, parsed and clamped.</summary>
public sealed class OutlineTests
{
    [Fact]
    public void IsOnByDefaultAndFainterOnPlants()
    {
        var outline = new RenderSettings().Outline;
        Assert.Equal((1f, 0.006f, 0.012f, 15f, 40f), (outline.Building.Strength, outline.Building.Threshold, outline.Building.ThresholdFull, outline.Building.FadeNear, outline.Building.FadeFar));
        Assert.Equal((0.35f, 0.04f, 0.15f, 3f, 12f), (outline.Foliage.Strength, outline.Foliage.Threshold, outline.Foliage.ThresholdFull, outline.Foliage.FadeNear, outline.Foliage.FadeFar));
        // The layout of outline.wgsl.
        Assert.Equal((1f, 0.006f, 40f), (outline.Decor.Strength, outline.Decor.Threshold, outline.Decor.FadeFar));
        Assert.Equal(144, Unsafe.SizeOf<OutlineUniforms>());
    }

    [Fact]
    public void PlantsPropsAndBuildingsAreSetApart()
    {
        var outline = Apply("outline.building.strength = 1\noutline.building.threshold = 0.02\noutline.building.color_max = 0.2 0.1 0\noutline.foliage.strength = 0.4\noutline.foliage.fade_curve = 2\noutline.decor.strength = 0.7\n");
        Assert.Equal((0.7f, 0.006f), (outline.Decor.Strength, outline.Decor.Threshold));
        Assert.Equal((1f, 0.02f, 1f, new Vector3(0.2f, 0.1f, 0f)), (outline.Building.Strength, outline.Building.Threshold, outline.Building.FadeCurve, outline.Building.ColorMax));
        Assert.Equal((0.4f, 0.04f, 2f, Vector3.Zero), (outline.Foliage.Strength, outline.Foliage.Threshold, outline.Foliage.FadeCurve, outline.Foliage.ColorMax));
    }

    [Fact]
    public void ValuesAreClampedAndUpperBoundsStayAboveLowerOnes()
    {
        var building = Apply("outline.building.strength = 3\noutline.building.threshold = 0.5\noutline.building.fade_near = 30\noutline.building.fade_far = 5\noutline.building.fade_curve = nan\noutline.building.color_min = -1 0.5 nan\noutline.building.color_max = 2 0.5 -1\n").Building;
        Assert.Equal(1f, building.Strength);
        Assert.True(building.ThresholdFull > building.Threshold);
        Assert.True(building.FadeFar > building.FadeNear);
        Assert.Equal(1f, building.FadeCurve);
        Assert.Equal(Vector3.Zero, building.ColorMin);
        Assert.Equal(new Vector3(1f, 0.5f, 0f), building.ColorMax);
    }

    [Fact]
    public void MaterialNamesItsGroup()
    {
        var entry = new MaterialEntry("Fern", "grey", MaterialEntry.NoRow, 0f, 0f, 0f, false, Vector3.One, Vector3.One);
        Assert.DoesNotContain("outline", MaterialsFile.Write([entry]));
        Assert.Equal(OutlineGroup.Building, MaterialsFile.Parse(MaterialsFile.Write([entry]), "test")[0].Outline);
        foreach (var (group, name) in new[] { (OutlineGroup.Foliage, "foliage"), (OutlineGroup.Decor, "decor") })
        {
            var text = MaterialsFile.Write([entry with { Outline = group }]);
            Assert.Contains($"material.Fern.outline = {name}\n", text);
            var read = MaterialsFile.Parse(text, "test");
            Assert.Equal(text, MaterialsFile.Write(read));
            var scene = new Scene("test");
            scene.Materials.Add(new Material("Fern", 0, 0f, Vector3.One, false));
            MaterialsFile.Apply(scene, read, Palette.Default, "test");
            Assert.Equal(group, scene.Materials[0].Outline);
            // --import-materials keeps the group.
            Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
            Assert.Equal(group, MaterialsFile.Import(scene, file, Palette.Default, new StringWriter())[0].Outline);
            Assert.Contains("outline", Assert.Throws<FormatException>(() => MaterialsFile.Parse(text.Replace($"outline = {name}", "outline = tree"), "test")).Message);
        }
    }

    private static OutlineSettings Apply(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        var settings = new RenderSettings();
        settings.Apply(file, new StringWriter());
        return settings.Outline;
    }
}

/// <summary>The lines through the real pipeline (needs a GPU adapter): white bars in front of a white wall.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class OutlineGpuTests
{
    private const int Size = 128;

    /// <summary>A wide bar has a full line on both sides, one pixel wide each; on narrow bars the lines are fainter, so they stay white.</summary>
    [Fact]
    public void LinesDoNotCoverThinBars()
    {
        var wide = Darkness(20f, OutlineGroup.Building);
        Assert.InRange(wide, 1.8f, 2.2f);
        Assert.InRange(Darkness(2f, OutlineGroup.Building), 0.2f, 0.45f * 2f);
        Assert.InRange(Darkness(1f, OutlineGroup.Building), 0f, 0.1f);
    }

    /// <summary>Every group is drawn with its own values, switched off one by one.</summary>
    [Fact]
    public void GroupsAreSwitchedApart()
    {
        foreach (var off in Enum.GetValues<OutlineGroup>())
        {
            foreach (var group in Enum.GetValues<OutlineGroup>())
                Assert.Equal(group != off, Darkness(20f, group, off) > 0.1f);
        }
    }

    // Lines on a bar of the given width in pixels: black pixels per picture row.
    private static float Darkness(float width, OutlineGroup group, OutlineGroup? off = null)
    {
        const float Distance = 5f;
        var half = width * Distance * MathF.Tan(MathF.PI / 6f) / Size;
        var scene = new Scene("outline");
        var row = new PaletteRow("white", 0, false, [new PaletteStop(0f, Vector3.One), new PaletteStop(1f, Vector3.One)], Vector3.One, 0, 0f);
        scene.PaletteOpen = scene.PaletteClosed = new Palette("test", [row]);
        scene.Materials.Add(new Material("Wall", 0, 0f, Vector3.One, true));
        scene.Materials.Add(new Material("Bar", 0, 0f, Vector3.One, true) { Outline = group });
        scene.Meshes.Add(BuiltinScenes.Box("wall", new Vector3(-20f, -20f, -4.2f), new Vector3(20f, 20f, -4f)));
        scene.Meshes.Add(BuiltinScenes.Box("bar", new Vector3(-half, -20f, -0.01f), new Vector3(half, 20f, 0f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, Vector4.One, 0));
        scene.Instances.Add(new MeshInstance(1, Matrix4x4.Identity, Vector4.One, 1));
        scene.Camera = new CameraPose(new Vector3(0f, 0f, Distance), 0f, 0f);
        var settings = new RenderSettings { BloomEnabled = false, TaaEnabled = false, FogEnabled = false };
        settings.Apply(Params("outline.foliage.fade_near = 15\noutline.foliage.fade_far = 40\n" + (off is { } o ? $"outline.{o.ToString().ToLowerInvariant()}.strength = 0\n" : "")), new StringWriter());
        var result = Headless.Render(scene, Size, Size, settings);
        Assert.Equal(0, result.GpuErrors);
        var white = result.Pixels[0];
        return Enumerable.Range(0, Size * Size).Sum(i => 1f - result.Pixels[i * 4] / (float)white) / Size;
    }

    private static ParamFile Params(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        return file;
    }
}
