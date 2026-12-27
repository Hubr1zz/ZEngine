using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

/// <summary>Lamps of a streamed world that the game changes (<see cref="IPresentation.Light"/>), from its world into the picture of a session.</summary>
public sealed class WorldLampTests
{
    /// <summary>The game with a lamp that dims with every tick.</summary>
    private sealed class DimmingGame(IGame game) : IGame
    {
        public string Name => game.Name;

        public InputLayout Input => game.Input;

        public WorldModuleRegistry Modules => game.Modules;

        public string AssetRoot => game.AssetRoot;

        public IReadOnlyDictionary<string, string> Scenes => game.Scenes;

        public World CreateWorld(ulong seed, int tickRate) => game.CreateWorld(seed, tickRate);

        public World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load) => game.CreateSceneWorld(scene, seed, tickRate, load);

        public InputFrame SampleInput(IInputSource source) => game.SampleInput(source);

        public void Present(World world, IPresentation show) => show.Light("entity.hall_lamp", new LightChange { Brightness = 1f - 0.25f * world.Tick });
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void TheGameDimsALamp()
    {
        const string folder = "testbed/assets/worlds/three_rooms/three_rooms";
        var root = CreatureScenes.Root;
        var game = new DimmingGame(TestGame.Game);
        var parameters = ParamFile.Load(Path.Combine(root, folder + ".params"));
        using var session = StreamSession.Open(Path.Combine(root, folder + ".world"), new SceneHost(game, root), root, false, 1, null);
        var settings = new RenderSettings();
        settings.Apply(parameters, TextWriter.Null);
        settings.ProbeEnabled = false;
        var scene = session.CreateScene(new PaletteSource(settings, Path.GetDirectoryName(Path.Combine(root, folder))!, TextWriter.Null));
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, 64, 36);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        using var world = game.CreateWorld(1, FixedTimestep.DefaultTickRate);
        var presentation = new Presentation(game, session, TextWriter.Null);
        var whole = 0f;
        for (var tick = 0; tick <= 4; tick++)
        {
            presentation.Refresh(world);
            renderer.Render(target, new CameraPose(new Vector3(0f, 1.6f, 0f), 0f, 0f), settings, null);
            var lamp = scene.Lights.Where(light => light.Name == "hall_lamp").Sum(light => light.Intensity);
            if (tick == 0)
                whole = lamp;
            Assert.True(whole > 0f);
            Assert.Equal(whole * (1f - 0.25f * tick), lamp, 0.001f);
            world.Step(InputFrame.Neutral(game.Input));
        }
        Assert.Equal(0, gpu.ErrorCount);
    }
}
