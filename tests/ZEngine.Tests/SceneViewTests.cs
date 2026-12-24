using ZEngine.Core.Scenes;
using ZEngine.Editor;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>The drawn scene follows the edited text: swapping it into a running renderer gives the picture of a fresh one; the light is baked in the background.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class SceneViewTests : IDisposable
{
    private const string Room = "entity.floor.box.size = 8 0.2 8\nentity.crate.transform.position = {0} 0.6 0\nentity.crate.box.size = 1 1 1\nentity.lamp.transform.position = 0 3 1\nentity.lamp.light.intensity = 60\nentity.lamp.light.range = 12\n";

    private readonly string _folder = Directory.CreateTempSubdirectory("zengine-view-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ComposedScene Compose(string text)
    {
        var path = Path.Combine(_folder, "room.scene");
        File.WriteAllText(path, text);
        return ComposedScene.Load(path, new PrefabLibrary(TestScenes.Registry));
    }

    private SceneBuilder Builder() => new(_folder, null, null, 1, _ => new PaletteSet(Palette.Default, Palette.Default, RegionPalettes.None));

    private static byte[] Draw(Renderer renderer, GpuDevice gpu, RenderSettings settings)
    {
        using var target = new OffscreenTarget(gpu, 160, 90);
        using var readback = new Readback(gpu, 160, 90);
        for (var i = 0; i < 4; i++)
            renderer.Render(target, new CameraPose(new(0f, 2f, 5f), 0f, -0.3f), settings, readback);
        return readback.Pixels.ToArray();
    }

    private static double Difference(byte[] a, byte[] b)
    {
        var sum = 0.0;
        for (var i = 0; i < a.Length; i++)
            sum += Math.Abs(a[i] - b[i]);
        return sum / a.Length;
    }

    [Fact]
    public void SwappedSceneLooksLikeAFreshRenderer()
    {
        using var gpu = GpuDevice.Create(null);
        var settings = new RenderSettings { TaaEnabled = false, FogEnabled = false, ProbeEnabled = false };
        using var view = new SceneView(gpu, ZEngine.WebGPU.WGPUTextureFormat.RGBA8Unorm, Builder(), settings, Path.Combine(_folder, "bake"), Compose(string.Format(Room, "-2")), TextWriter.Null);
        var renderer = view.Renderer;
        var before = Draw(renderer, gpu, settings);
        // Moved, one box more, one light less; then back to the start.
        var changed = Compose(string.Format(Room, "1.5").Replace("entity.lamp.light.range = 12\n", "") + "entity.post.transform.position = -1 1 -1\nentity.post.box.size = 0.3 2 0.3\n");
        view.Show(changed, dragging: true);
        Assert.Same(renderer, view.Renderer);
        Assert.Equal(["entity.crate", "entity.floor", "entity.post"], view.Scene.InstanceOwners);
        var swapped = Draw(view.Renderer, gpu, settings);
        using var fresh = new SceneView(gpu, ZEngine.WebGPU.WGPUTextureFormat.RGBA8Unorm, Builder(), settings, Path.Combine(_folder, "bake"), changed, TextWriter.Null);
        var expected = Draw(fresh.Renderer, gpu, settings);
        Assert.True(Difference(before, expected) > 1, "the edit must be visible for this test to mean anything");
        Assert.True(Difference(swapped, expected) < 0.05, $"mean difference {Difference(swapped, expected):F3}");
        view.Show(Compose(string.Format(Room, "-2")), dragging: false);
        var back = Draw(view.Renderer, gpu, settings);
        Assert.True(Difference(back, before) < 0.05, $"mean difference {Difference(back, before):F3}");
        Assert.Equal(0, gpu.UnexpectedErrorCount);
    }

    [Fact]
    public void AMissingModelIsLeftOutAndNamed()
    {
        using var gpu = GpuDevice.Create(null);
        var room = string.Format(Room, "0");
        using var view = View(gpu, room);
        var instances = view.Scene.Instances.Count;
        view.Show(Compose(room + "entity.statue.model.source = gone.glb\n"), dragging: false);
        Assert.Null(view.Error);
        Assert.Contains("gone.glb", view.BrokenModels);
        Assert.Equal(instances, view.Scene.Instances.Count);
        view.Show(Compose(room), dragging: false);
        Assert.Null(view.BrokenModels);
    }

    [Fact]
    public void ASceneThatCannotBeDrawnKeepsThePictureAndSaysWhy()
    {
        const string twoDefaults = "entity.one.camera.default = 1\nentity.two.camera.default = 1\n";
        using var gpu = GpuDevice.Create(null);
        using var view = View(gpu, string.Format(Room, "0"));
        var scene = view.Scene;
        view.Show(Compose(twoDefaults), dragging: false);
        Assert.Contains("entity.two", view.Error);
        Assert.Same(scene, view.Scene);
        view.Show(Compose(string.Format(Room, "1")), dragging: false);
        Assert.Null(view.Error);
        // Opened like that, it starts empty and shows everything once it is repaired.
        using var opened = View(gpu, twoDefaults);
        Assert.Contains("entity.two", opened.Error);
        opened.Show(Compose(string.Format(Room, "1")), dragging: false);
        Assert.Null(opened.Error);
        Assert.Equal(view.Scene.Instances.Count, opened.Scene.Instances.Count);
    }

    private SceneView View(GpuDevice gpu, string text) => new(gpu, ZEngine.WebGPU.WGPUTextureFormat.RGBA8Unorm, Builder(), new RenderSettings { ProbeEnabled = false }, Path.Combine(_folder, "bake"), Compose(text), TextWriter.Null);

    [Fact]
    public void TheLightIsBakedAfterAPauseAndAnEditRestartsIt()
    {
        var settings = new RenderSettings { ProbeEnabled = true };
        using var baker = new LightBaker(Builder(), () => settings.Copy(), Path.Combine(_folder, "bake"));
        baker.Request(Compose(string.Format(Room, "0")), now: true);
        Assert.False(baker.Poll(hold: true, out _));
        Assert.Equal(LightState.Waiting, baker.State);
        Assert.False(baker.Poll(hold: false, out _));
        Assert.Equal(LightState.Baking, baker.State);
        // The edit during the bake: only the second scene's light arrives.
        baker.Request(Compose(string.Format(Room, "2")));
        Assert.Equal(LightState.Waiting, baker.State);
        ProbeVolume? volume = null;
        Assert.True(SpinWait.SpinUntil(() => baker.Poll(hold: false, out volume), TimeSpan.FromSeconds(60)));
        Assert.NotNull(volume);
        Assert.Null(baker.Error);
        Assert.Equal(LightState.Current, baker.State);
    }
}
