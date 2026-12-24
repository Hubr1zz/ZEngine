using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Post settings by region: zone weights and blending (<see cref="PostZones"/>), the post.* keys and the CPU mirror of the vignette.</summary>
public sealed class PostTests
{
    private static readonly PostZone Room = new("room", new Vector3(10f, 2f, 0f), Quaternion.Identity, new Vector3(8f, 4f, 6f), 2f, 0, 0.5f);

    [Fact]
    public void ZoneIsFullInsideAndFadesOverTheBlendDistance()
    {
        Assert.Equal(1f, Room.Weight(new Vector3(10f, 2f, 0f)));
        Assert.Equal(1f, Room.Weight(new Vector3(14f, 4f, 3f)));
        Assert.Equal(0.5f, Room.Weight(new Vector3(15f, 2f, 0f)), 5);
        Assert.Equal(0f, Room.Weight(new Vector3(16f, 2f, 0f)));
        Assert.Equal(0f, Room.Weight(new Vector3(30f, 2f, 0f)));
        // Outside a corner the distance is to the corner, not per axis.
        Assert.Equal(1f - MathF.Sqrt(2f) / 2f, Room.Weight(new Vector3(15f, 2f, 4f)), 5);
        var hard = Room with { Blend = 0f };
        Assert.Equal(1f, hard.Weight(new Vector3(14f, 2f, 0f)));
        Assert.Equal(0f, hard.Weight(new Vector3(14.01f, 2f, 0f)));
    }

    [Fact]
    public void ZoneFollowsItsRotation()
    {
        var turned = Room with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f) };
        // 8 m along x becomes 8 m along z.
        Assert.Equal(1f, turned.Weight(new Vector3(10f, 2f, 3.9f)));
        Assert.Equal(0f, turned.Weight(new Vector3(15.5f, 2f, 0f)));
    }

    [Fact]
    public void ZonesBlendFromTheSceneValueAndHigherPriorityCovers()
    {
        var zones = new PostZones([Room with { Name = "inner", Priority = 1, Size = new Vector3(2f, 4f, 2f), Blend = 0f, Vignette = 0f }, Room]);
        Assert.Equal(["room", "inner"], zones.Zones.Select(zone => zone.Name));
        Assert.Equal(new PostBlend(0.1f, null, 0f), zones.Blend(new Vector3(-20f, 0f, 0f), 0.1f));
        var half = zones.Blend(new Vector3(15f, 2f, 0f), 0.1f);
        Assert.Equal(0.3f, half.Vignette, 5);
        Assert.Equal("room", half.Zone);
        Assert.Equal(0.5f, half.Weight, 5);
        Assert.Equal(0.5f, zones.Blend(new Vector3(13f, 2f, 0f), 0.1f).Vignette, 5);
        var covered = zones.Blend(new Vector3(10f, 2f, 0f), 0.1f);
        Assert.Equal(0f, covered.Vignette);
        Assert.Equal("inner", covered.Zone);
        Assert.Equal(new PostBlend(0.2f, null, 0f), PostZones.None.Blend(Vector3.Zero, 0.2f));
    }

    [Fact]
    public void ZonesComeFromTheSceneText()
    {
        var scene = TestScenes.Compose("""
            entity.dark_room.transform.position = 10 2 0
            entity.dark_room.transform.rotation = 0 90 0
            entity.dark_room.transform.scale = 3 3 3
            entity.dark_room.post_zone.blend = 1
            entity.dark_room.post_zone.priority = 2
            entity.dark_room.post_zone.size = 8 4 6
            entity.dark_room.post_zone.vignette = 0.6
            """.Replace("            ", ""));
        var zone = Assert.Single(PostZones.FromScene(scene).Zones);
        Assert.Equal("dark_room", zone.Name);
        Assert.Equal(new Vector3(8f, 4f, 6f), zone.Size);
        Assert.Equal(2, zone.Priority);
        Assert.Equal(0.6f, zone.Vignette);
        // Rotated a quarter turn about y, scale ignored: 8 m now runs along z.
        Assert.Equal(1f, zone.Weight(new Vector3(10f, 2f, 3.9f)));
        Assert.Equal(0f, zone.Weight(new Vector3(14.5f, 2f, 0f)));
        Assert.Empty(PostZones.FromScene(null).Zones);
    }

    [Fact]
    public void ParamsApplyPostKeys()
    {
        var settings = new RenderSettings();
        Assert.Equal(0f, settings.PostVignette);
        Assert.Equal(0f, settings.PostDither);
        settings.Apply(Params("post.vignette = 2\npost.vignette_inner = 0.5\npost.vignette_outer = 0.2\npost.dither = 1\ndebug.view = vignette\n"));
        Assert.Equal(1f, settings.PostVignette);
        Assert.Equal(0.5f, settings.PostVignetteInner);
        Assert.Equal(0.51f, settings.PostVignetteOuter, 5);
        Assert.Equal(1f, settings.PostDither);
        Assert.Equal(DebugView.Vignette, settings.DebugView);
        Assert.False(settings.TaaAllowedInView);
    }

    /// <summary>The testbed params files write every post.* key (P1: all values written).</summary>
    [Theory]
    [InlineData("testbed/assets/testbed.params")]
    [InlineData("testbed/assets/a2_shaft.params")]
    [InlineData("testbed/assets/worlds/rain_house/rain_house.params")]
    [InlineData("testbed/assets/meadow/meadow.params")]
    [InlineData("testbed/assets/pond/pond.params")]
    [InlineData("testbed/assets/worlds/three_rooms/three_rooms.params")]
    public void ParamsFilesWriteEveryPostKey(string relative)
    {
        var file = ParamFile.Load(Path.Combine(TestRepo.Root, relative));
        foreach (var key in new[] { "post.vignette", "post.vignette_inner", "post.vignette_outer", "post.dither" })
            Assert.True(file.TryGetString(key, out _), $"{relative} lacks {key}");
    }

    [Fact]
    public void VignetteIsOneInTheMiddleAndFullStrengthInTheCorner()
    {
        Assert.Equal(1f, ColorMath.Vignette(640, 360, 1280, 720, 0.5f, 0.4f, 1f));
        Assert.Equal(0.5f, ColorMath.Vignette(0, 0, 1280, 720, 0.5f, 0.4f, 1f), 2);
        // Round on a wide picture: the same distance from the center gives the same factor along x and y.
        Assert.Equal(ColorMath.Vignette(640 + 300, 360, 1280, 720, 0.5f, 0.1f, 1f), ColorMath.Vignette(640, 360 + 300, 1280, 720, 0.5f, 0.1f, 1f), 5);
        var previous = 1f;
        for (var x = 640; x < 1280; x += 16)
        {
            var factor = ColorMath.Vignette(x, 360, 1280, 720, 0.5f, 0.4f, 1f);
            Assert.True(factor <= previous);
            previous = factor;
        }
        Assert.Equal(1f, ColorMath.Vignette(0, 0, 1280, 720, 0f, 0.4f, 1f));
    }

    [Fact]
    public void DitherStaysWithinHalfAStepAndAveragesOut()
    {
        var sum = 0f;
        for (var y = 0; y < 64; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                var offset = ColorMath.Dither(x, y, 1f) * 255f;
                Assert.InRange(offset, -0.5f, 0.5f);
                sum += offset;
            }
        }
        Assert.InRange(sum / 4096f, -0.02f, 0.02f);
    }

    private static ParamFile Params(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        return file;
    }
}

/// <summary>The vignette and the dither through the real present pass (needs a GPU adapter).</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class PostGpuTests
{
    private const int Width = 320;
    private const int Height = 180;

    /// <summary>A lit floor filling the picture, with one post zone around the origin.</summary>
    private static Scene Floor()
    {
        var scene = new Scene("postfloor")
        {
            Source = TestScenes.Compose("entity.zone.transform.position = 0 2 0\nentity.zone.transform.rotation = 0 0 0\nentity.zone.transform.scale = 1 1 1\nentity.zone.post_zone.blend = 2\nentity.zone.post_zone.priority = 0\nentity.zone.post_zone.size = 4 4 4\nentity.zone.post_zone.vignette = 0.8\n"),
        };
        var material = scene.DefaultMaterialIndex();
        scene.Meshes.Add(BuiltinScenes.Box("ground", new Vector3(-50f, -0.1f, -50f), new Vector3(50f, 0f, 50f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(0.8f, 0.8f, 0.8f, 1f), material));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, -Vector3.UnitY, Vector3.One, 3f, 0f, 0f, 0f));
        return scene;
    }

    private static CameraPose Down(Vector3 position) => new(position, 0f, -MathF.PI / 2f + 0.01f);

    [Fact]
    public void DebugViewMatchesTheCpuMirrorAndFollowsTheZone()
    {
        var scene = Floor();
        var settings = new RenderSettings { DebugView = DebugView.Vignette, BloomEnabled = false, PostVignette = 0.25f, PostVignetteInner = 0.3f, PostVignetteOuter = 0.9f };
        var outside = Headless.Render(scene, Width, Height, settings, Down(new Vector3(30f, 2f, 0f)));
        var inside = Headless.Render(scene, Width, Height, settings, Down(new Vector3(0f, 2f, 0f)));
        var between = Headless.Render(scene, Width, Height, settings, Down(new Vector3(3f, 2f, 0f)));
        Assert.Equal(0, outside.GpuErrors + inside.GpuErrors + between.GpuErrors);
        foreach (var (result, strength) in new[] { (outside, 0.25f), (inside, 0.8f), (between, 0.525f) })
        {
            for (var y = 0; y < Height; y += 7)
            {
                for (var x = 0; x < Width; x += 11)
                {
                    var expected = ColorMath.Vignette(x, y, Width, Height, strength, 0.3f, 0.9f) * 255f;
                    Assert.InRange(result.Pixels[(y * Width + x) * 4], expected - 1.01f, expected + 1.01f);
                }
            }
        }
    }

    [Fact]
    public void VignetteDarkensTheCornersOnlyAndZeroChangesNothing()
    {
        var scene = Floor();
        var camera = Down(new Vector3(30f, 2f, 0f));
        var plain = Headless.Render(scene, Width, Height, new RenderSettings { BloomEnabled = false }, camera);
        var zero = Headless.Render(scene, Width, Height, new RenderSettings { BloomEnabled = false, PostVignetteInner = 0.2f, PostVignetteOuter = 0.7f }, camera);
        var dark = Headless.Render(scene, Width, Height, new RenderSettings { BloomEnabled = false, PostVignette = 0.6f }, camera);
        Assert.Equal(plain.Pixels, zero.Pixels);
        var center = (Height / 2 * Width + Width / 2) * 4;
        var corner = (2 * Width + 2) * 4;
        Assert.Equal(plain.Pixels[center], dark.Pixels[center]);
        Assert.True(dark.Pixels[corner] + 20 < plain.Pixels[corner], $"corner {dark.Pixels[corner]} vs {plain.Pixels[corner]}");
        // Other debug views show their values without the vignette.
        var debug = new RenderSettings { BloomEnabled = false, DebugView = DebugView.LightPos };
        var debugDark = new RenderSettings { BloomEnabled = false, DebugView = DebugView.LightPos, PostVignette = 0.6f, PostDither = 1f };
        Assert.Equal(Headless.Render(scene, Width, Height, debug, camera).Pixels, Headless.Render(scene, Width, Height, debugDark, camera).Pixels);
    }

    [Fact]
    public void DitherMovesPixelsByAtMostOneStep()
    {
        var scene = Floor();
        var camera = Down(new Vector3(30f, 2f, 0f));
        var plain = Headless.Render(scene, Width, Height, new RenderSettings { BloomEnabled = false }, camera);
        var dithered = Headless.Render(scene, Width, Height, new RenderSettings { BloomEnabled = false, PostDither = 1f }, camera);
        var changed = 0;
        for (var i = 0; i < plain.Pixels.Length; i++)
        {
            var delta = Math.Abs(plain.Pixels[i] - dithered.Pixels[i]);
            Assert.True(delta <= 1, $"byte {i}: {plain.Pixels[i]} -> {dithered.Pixels[i]}");
            changed += delta;
        }
        Assert.True(changed > 0, "dither changed nothing");
    }
}
