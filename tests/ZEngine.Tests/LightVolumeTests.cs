using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Lights of the scene text (<see cref="LightComponent"/>), their volumetric values included.</summary>
public sealed class LightVolumeTests
{
    [Fact]
    public void LightComponentsBecomeLights()
    {
        var scene = TestScenes.Compose("""
            entity.lamp.transform.position = 1 2 3
            entity.lamp.transform.rotation = -90 0 0
            entity.lamp.light.type = spot
            entity.lamp.light.intensity = 100
            entity.lamp.light.range = 10
            entity.lamp.light.outer_cone = 30
            entity.lamp.light.vol_intensity = 0.5
            entity.lamp.light.vol_range = 2
            entity.lamp.light.bounce_row = warm
            entity.lamp.light.follow_sky = 1
            entity.sky.light.type = directional

            """);
        Light[] lights = [.. SceneLoader.ReadLights(scene)];
        Assert.Equal(["lamp", "sky"], lights.Select(light => light.Name));
        var lamp = lights[0];
        Assert.Equal((LightType.Spot, new Vector3(1f, 2f, 3f), 100f, 10f, 0.5f, 2f, "warm"), (lamp.Type, lamp.Position, lamp.Intensity, lamp.Range, lamp.VolIntensity, lamp.VolRange, lamp.BounceRow));
        Assert.Equal([true, false], lights.Select(light => light.FollowsSky));
        Assert.True(Vector3.Distance(-Vector3.UnitY, lamp.Direction) < 1e-6f);
        Assert.Equal(MathF.PI / 6f, lamp.OuterConeAngle, 5);
        Assert.Equal(-Vector3.UnitZ, lights[1].Direction);
        Assert.Equal(float.PositiveInfinity, lights[1].Range);
    }

    /// <summary>light.scatter_* add a weak point light on the beam that takes no shadow map and gives the probes nothing.</summary>
    [Fact]
    public void AGlowStandsOnTheBeamWithoutShadowOrProbeLight()
    {
        var source = TestScenes.Compose("""
            entity.lamp.transform.position = 1 8 3
            entity.lamp.transform.rotation = -90 0 0
            entity.lamp.light.type = spot
            entity.lamp.light.intensity = 100
            entity.lamp.light.tint = 1
            entity.lamp.light.follow_sky = 1
            entity.lamp.light.scatter_intensity = 5
            entity.lamp.light.scatter_radius = 4
            entity.lamp.light.scatter_distance = 6

            """);
        Light[] lights = [.. SceneLoader.ReadLights(source)];
        Assert.Equal([false, true], lights.Select(light => light.IsGlow));
        var glow = lights[1];
        Assert.True(glow.FollowsSky);
        Assert.Equal((LightType.Point, 5f, 4f, 0f, 0f), (glow.Type, glow.Intensity, glow.Range, glow.Tint, glow.VolIntensity));
        Assert.True(Vector3.Distance(new Vector3(1f, 2f, 3f), glow.Position) < 1e-4f);
        Assert.Equal(ProbeCache.LightKey([lights[0]]), ProbeCache.LightKey(lights));
        Assert.Equal(0f, ProbeBaker.Luminous(glow));

        var frame = new ShadowFrame();
        ShadowSetup.Compute(frame, lights, (new Vector3(-9f), new Vector3(9f)), new RenderSettings(), new ShadowCamera(new CameraPose(Vector3.Zero, 0f, 0f), 60f, 1f, 0.1f));
        Assert.Equal((1u, 0u, 1), (frame.Lights[0].Shadowed, frame.Lights[1].Shadowed, frame.LocalLayerCount));
        Assert.Equal((0f, 1f), (frame.Lights[0].Size, frame.Lights[1].Size));
    }

    /// <summary>The lights of a2_shaft moved from the glTF file into the scene text: both must still say the same.</summary>
    [Fact]
    public void A2ShaftLightsMatchTheModel()
    {
        var model = GltfLoader.Load(Path.Combine(TestRepo.Root, "testbed", "assets", "a2_shaft.glb"), TextWriter.Null);
        Light[] lights = [.. SceneLoader.ReadLights(Core.Scenes.ComposedScene.Load(Path.Combine(TestRepo.Root, "testbed", "assets", "a2_shaft.scene"), TestScenes.Prefabs()))];
        Assert.Equal(model.Lights.Select(light => light.Name), lights.Select(light => light.Name));
        foreach (var (expected, actual) in model.Lights.Zip(lights))
        {
            Assert.Equal((expected.Type, expected.Position, expected.Color, expected.Intensity, expected.Range), (actual.Type, actual.Position, actual.Color, actual.Intensity, actual.Range));
            if (expected.Type != LightType.Point)
                Assert.True(Vector3.Distance(expected.Direction, actual.Direction) < 2e-7f);
        }
        Assert.Equal(1.2f, lights[0].VolRange);
    }
}
