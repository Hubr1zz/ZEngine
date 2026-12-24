using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>GPU-culled mesh draws (<see cref="MeshCullPass"/>) through the real geometry and shadow passes (needs a GPU adapter).</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class MeshCullFieldGpuTests(ITestOutputHelper output)
{
    private const int Width = 320;
    private const int Height = 180;

    /// <summary>A floor with a grid of pillars under a sun, a shadowed spot lamp and a shadowed point lamp.</summary>
    private static Scene Field(int perSide)
    {
        var scene = new Scene("cullfield");
        var material = scene.DefaultMaterialIndex();
        scene.Meshes.Add(BuiltinScenes.Box("ground", new Vector3(-60f, -0.1f, -60f), new Vector3(60f, 0f, 60f)));
        scene.Meshes.Add(BuiltinScenes.Box("pillar", new Vector3(-0.3f, 0f, -0.3f), new Vector3(0.3f, 1f, 0.3f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(0.8f, 0.8f, 0.8f, 1f), material));
        var step = 110f / perSide;
        for (var x = 0; x < perSide; x++)
        {
            for (var z = 0; z < perSide; z++)
            {
                var world = Matrix4x4.CreateScale(1f, 0.5f + (x * 7 + z * 3) % 5, 1f) * Matrix4x4.CreateRotationY(x * 0.37f + z * 0.11f) * Matrix4x4.CreateTranslation(-55f + x * step, 0f, -55f + z * step);
                scene.Instances.Add(new MeshInstance(1, world, new Vector4(0.6f, 0.5f, 0.4f, 1f), material));
            }
        }
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(0.4f, -1f, 0.3f)), Vector3.One, 3f, 0f, 0f, 0f));
        scene.Lights.Add(new Light(LightType.Spot, new Vector3(2f, 6f, -3f), Vector3.Normalize(new Vector3(0.2f, -1f, -0.3f)), new Vector3(1f, 0.8f, 0.6f), 400f, 30f, 0.3f, 0.6f));
        scene.Lights.Add(new Light(LightType.Point, new Vector3(-6f, 2f, -8f), -Vector3.UnitY, new Vector3(0.6f, 0.8f, 1f), 200f, 25f, 0f, 0f));
        return scene;
    }

    private static RenderSettings Settings(bool cull, bool taa) => new() { BloomEnabled = false, TaaEnabled = taa, CullEnabled = cull };

    [Fact]
    public void TheCulledPictureEqualsDrawingEverything()
    {
        CameraPose[] poses = [new(new Vector3(0f, 5f, 6f), 0f, -0.45f), new(new Vector3(-20f, 1.2f, -4f), 1.2f, -0.05f), new(new Vector3(0f, 40f, -8f), 0f, -1.5f), new(new Vector3(30f, 2f, 30f), 3.1f, 0.3f)];
        foreach (var taa in (ReadOnlySpan<bool>)[false, true])
        {
            foreach (var pose in poses)
            {
                var culled = Headless.Render(Field(24), Width, Height, Settings(true, taa), pose, frames: taa ? 3 : 1, gpuTiming: true);
                var all = Headless.Render(Field(24), Width, Height, Settings(false, taa), pose, frames: taa ? 3 : 1, gpuTiming: true);
                Assert.Equal(0, culled.GpuErrors + all.GpuErrors);
                Assert.Equal(all.Pixels, culled.Pixels);
                Assert.Equal(0, all.MeshDrawsCulled);
                Assert.Equal(all.MeshDraws, culled.MeshDraws + culled.MeshDrawsCulled);
                Assert.True(culled.MeshDrawsCulled > all.MeshDraws / 4, $"only {culled.MeshDrawsCulled} of {all.MeshDraws} draws were skipped at {pose.Position}");
            }
        }
    }

    /// <summary>What the culling saves on a scene with many instances (numbers for docs; asserts only that it never costs draws).</summary>
    [Fact]
    public void ManyInstancesCostLessWithCulling()
    {
        var pose = new CameraPose(new Vector3(0f, 5f, 6f), 0f, -0.45f);
        foreach (var cull in (ReadOnlySpan<bool>)[false, true, false, true])
        {
            var result = Headless.Render(Field(64), 1280, 720, Settings(cull, false), pose, frames: 120, gpuTiming: true);
            var frame = result.FrameMs.Skip(20).Order().ToArray();
            var shadow = result.ShadowGpuMs?.Skip(20).Order().ToArray();
            var main = result.MainGpuMs?.Skip(20).Order().ToArray();
            output.WriteLine($"cull {(cull ? "on " : "off")}: {result.MeshDraws} draws, {result.MeshDrawsCulled} culled, {result.ShadowLayers} shadow layers; cpu frame median {frame[frame.Length / 2]:F3} ms; gpu shadow median {(shadow == null ? double.NaN : shadow[shadow.Length / 2]):F3} ms, geometry..present {(main == null ? double.NaN : main[main.Length / 2]):F3} ms ({result.AdapterName})");
            Assert.Equal(cull, result.MeshDrawsCulled > 0);
        }
    }
}
