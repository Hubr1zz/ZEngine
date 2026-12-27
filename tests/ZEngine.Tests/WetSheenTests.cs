using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>The highlight of point and spot lights on wet surfaces (wetness.wgsl wet_lamp_sheen; docs/雨淋潮湿.md 第 2 节).</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class WetSheenGpuTests
{
    private const int Size = 128;

    /// <summary>A lamp over a wet floor, no sun: the highlight lies where the floor mirrors the lamp, below the middle of the picture.</summary>
    [Fact]
    public void ALampLeavesAHighlightOnAWetFloor()
    {
        var (total, center) = Added(wetness: 1f);
        Assert.True(total > 2000f, $"no highlight ({total})");
        Assert.InRange(center.X, Size * 0.4f, Size * 0.6f);
        Assert.InRange(center.Y, Size * 0.35f, Size * 0.75f);
        // Half as wet, a weaker highlight; a box between the lamp and the floor takes it away.
        Assert.InRange(Added(wetness: 0.5f).Total / total, 0.2f, 0.9f);
        Assert.True(Added(wetness: 1f, isScreened: true).Total < total * 0.05f, "the lamp's shadow keeps the highlight");
    }

    [Fact]
    public void DryFloorsLitMaterialsAndZeroSheenStayAsTheyWere()
    {
        Assert.Equal(Render(0f, 0f), Render(0f, 0.05f));
        Assert.Equal(Render(1f, 0f, ShadingModel.Lit), Render(1f, 0.05f, ShadingModel.Lit));
        Assert.Equal(Render(1f, 0.05f, isClustered: false), Render(1f, 0.05f));
    }

    /// <summary>Light that wet.sheen adds (sum of the red channel over the picture) and where its middle lies, in pixels.</summary>
    private static (float Total, Vector2 Center) Added(float wetness, bool isScreened = false)
    {
        var plain = Render(wetness, 0f, isScreened: isScreened);
        var shiny = Render(wetness, 0.05f, isScreened: isScreened);
        var sum = Vector2.Zero;
        var total = 0f;
        for (var i = 0; i < plain.Length; i += 4)
        {
            Assert.True(shiny[i] >= plain[i]);
            var added = shiny[i] - plain[i];
            sum += new Vector2(i / 4 % Size, i / 4 / Size) * added;
            total += added;
        }
        return (total, sum / MathF.Max(total, 1f));
    }

    private static byte[] Render(float wetness, float sheen, ShadingModel shading = ShadingModel.Palette, bool isScreened = false, bool isClustered = true)
    {
        var scene = new Scene("wet");
        var row = new PaletteRow("floor", 0, false, [new PaletteStop(0f, new Vector3(0.1f)), new PaletteStop(1f, new Vector3(0.5f))], new Vector3(0.3f), 0, 0f);
        scene.PaletteOpen = scene.PaletteClosed = new Palette("test", [row]);
        scene.Materials.Add(new Material("Floor", 0, 0f, new Vector3(0.3f), false) { Shading = shading, Wetness = wetness });
        scene.Meshes.Add(BuiltinScenes.Box("floor", new Vector3(-8f, -0.2f, -8f), new Vector3(8f, 0f, 8f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(0.3f, 0.3f, 0.3f, 1f), 0));
        if (isScreened)
        {
            // A dry box between the lamp and the place on the floor that mirrors it toward the camera, clear of the camera's view of that place.
            scene.Meshes.Add(BuiltinScenes.Box("screen", new Vector3(-0.5f, 0.55f, 0.7f), new Vector3(0.5f, 0.95f, 1.3f)));
            scene.Materials.Add(new Material("Screen", 0, 0f, new Vector3(0.3f), false));
            scene.Instances.Add(new MeshInstance(1, Matrix4x4.Identity, new Vector4(0.3f, 0.3f, 0.3f, 1f), 1));
        }
        scene.Lights.Add(new Light(LightType.Point, new Vector3(0f, 1.5f, 0f), -Vector3.UnitY, new Vector3(1f, 0.8f, 0.6f), 60f, 20f, 0f, 0f));
        scene.Camera = new CameraPose(new Vector3(0f, 1.5f, 4f), 0f, -0.64f);
        var settings = new RenderSettings { BloomEnabled = false, TaaEnabled = false, FogEnabled = false, WetSheen = sheen, ClusterEnabled = isClustered };
        var result = Headless.Render(scene, Size, Size, settings);
        Assert.Equal(0, result.GpuErrors);
        return result.Pixels;
    }
}
