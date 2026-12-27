using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>A game switching the scene's particle emitters (docs/表现通道设计.md): by the whole name of the entity, and back to the text.</summary>
public sealed class EmitterShareTests
{
    private const string Type = "spawn = lifetime velocity\nspawn.lifetime.min = 0.5\nspawn.lifetime.max = 0.5\nspawn.velocity.base = 0 0 0\nspawn.velocity.jitter = 0 0 0\nrender = sprite light\nrender.sprite.min_px = 1\nrender.sprite.soft_depth = 0.1\nrender.sprite.reactive = 0\nrender.light.row = fog\nrender.light.brightness = 1\nrender.light.phase_g = 0\nrender.light.ambient = 20\n";

    // Two emitters, each with a type of its own, the name of one beginning with the name of the other.
    private static Scene TwoEmitters()
    {
        var scene = BuiltinScenes.FogPlane();
        scene.Camera = new CameraPose(new Vector3(0f, 0f, -45f), 0f, 0f);
        var types = new Dictionary<string, ParticleType>();
        foreach (var name in new[] { "steam", "sparks" })
            types[name] = ParticleType.Parse(name, Type, name + ".particle", _ => null);
        scene.Particles = new ParticleScene
        {
            Types = types,
            Emitters =
            [
                new ParticleEmitter("pipe", "steam", EmitterShape.Box, new Vector3(-1f, 0f, -49f), new Vector3(0.5f, 0.5f, 0.2f), 200f, 1f),
                new ParticleEmitter("pipe_end", "sparks", EmitterShape.Box, new Vector3(1f, 0f, -49f), new Vector3(0.5f, 0.5f, 0.2f), 200f, 1f),
            ],
        };
        return scene;
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void AnEmitterIsSwitchedByItsWholeNameAndComesBack()
    {
        var scene = TwoEmitters();
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, 64, 64);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        var pass = renderer.Graph.Passes.OfType<ParticlePass>().Single();
        var settings = new RenderSettings { BloomEnabled = false, TaaEnabled = false };

        int SleepingAfter(int frames)
        {
            for (var i = 0; i < frames; i++)
                renderer.Render(target, scene.DefaultCamera(), settings, null);
            return pass.Sleeping;
        }

        Assert.Equal(0, SleepingAfter(30));
        Assert.False(renderer.SetEmitterShare("pip", 0f));
        Assert.False(renderer.SetEmitterShare("entity.pipe", 0f));
        Assert.True(renderer.SetEmitterShare("pipe", 0f));
        // Its type goes to sleep when the last particle is gone; the one whose name only begins the same keeps spawning.
        Assert.Equal(1, SleepingAfter(90));
        Assert.True(renderer.SetEmitterShare("pipe", 0.5f));
        Assert.Equal(0, SleepingAfter(5));
        Assert.True(renderer.SetEmitterShare("pipe", 0f));
        Assert.True(renderer.SetEmitterShare("pipe_end", 0f));
        Assert.Equal(2, SleepingAfter(90));
        renderer.ResetEmitterShares();
        Assert.Equal(0, SleepingAfter(5));
        Assert.Equal(0, gpu.ErrorCount);
    }
}
