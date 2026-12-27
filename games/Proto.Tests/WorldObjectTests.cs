using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

/// <summary>Things of a streamed world that the game moves (<see cref="IPresentation.Object"/>), from its world into the picture of a session.</summary>
public sealed class WorldObjectTests
{
    /// <summary>The game with a crate that goes 1 m to the right with every tick, and home after the third.</summary>
    private sealed class MovingGame(IGame game) : IGame
    {
        public string Name => game.Name;

        public InputLayout Input => game.Input;

        public WorldModuleRegistry Modules => game.Modules;

        public string AssetRoot => game.AssetRoot;

        public IReadOnlyDictionary<string, string> Scenes => game.Scenes;

        public World CreateWorld(ulong seed, int tickRate) => game.CreateWorld(seed, tickRate);

        public World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load) => game.CreateSceneWorld(scene, seed, tickRate, load);

        public InputFrame SampleInput(IInputSource source) => game.SampleInput(source);

        public void Present(World world, IPresentation show)
        {
            if (world.Tick <= 3)
                show.Object("entity.test_crate", new Vector3(-2f + world.Tick, 1.2f, -3f), Quaternion.Identity);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void TheGameMovesACrate()
    {
        var root = CreatureScenes.Root;
        var folder = Path.Combine(Path.GetTempPath(), "zengine-tests", $"moves-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var file in Directory.GetFiles(Path.Combine(root, "testbed/assets/worlds/three_rooms")))
                File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
            // At home behind the camera.
            File.AppendAllText(Path.Combine(folder, "hall.scene"), """

                entity.test_crate.box.material = floor
                entity.test_crate.box.size = 0.8 0.8 0.8
                entity.test_crate.movable.indirect = 1
                entity.test_crate.transform.position = 0 1.2 3
                entity.test_crate.transform.rotation = 0 0 0
                entity.test_crate.transform.scale = 1 1 1

                """);
            var game = new MovingGame(TestGame.Game);
            using var session = StreamSession.Open(Path.Combine(folder, "three_rooms.world"), new SceneHost(game, root), root, false, 1, null);
            var settings = new RenderSettings();
            settings.Apply(ParamFile.Load(Path.Combine(folder, "three_rooms.params")), TextWriter.Null);
            settings.ProbeEnabled = false;
            settings.TaaEnabled = false;
            var scene = session.CreateScene(new PaletteSource(settings, Path.Combine(root, "testbed", "assets", "worlds", "three_rooms"), TextWriter.Null));
            using var gpu = GpuDevice.Create(null);
            using var target = new OffscreenTarget(gpu, 128, 72);
            using var readback = new Readback(gpu, 128, 72);
            using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
            using var world = game.CreateWorld(1, FixedTimestep.DefaultTickRate);
            var presentation = new Presentation(game, session, TextWriter.Null);

            var first = Draw(1f);
            var pictures = new List<byte[]> { first };
            for (var tick = 1; tick <= 4; tick++)
            {
                world.Step(InputFrame.Neutral(game.Input));
                presentation.AfterTick(world);
                var start = Draw(0f);
                var middle = Draw(0.5f);
                pictures.Add(Draw(1f));
                if (tick > 3)
                {
                    // Home without being asked for, and at once.
                    Assert.Equal(0, Different(start, pictures[^1]));
                    continue;
                }
                // Between two ticks a frame shows it on its way.
                Assert.Equal(0, Different(start, pictures[^2]));
                Assert.True(Different(middle, pictures[^1]) > 20 && Different(middle, pictures[^2]) > 20);
                Assert.True(Different(pictures[^1], pictures[^2]) > 20);
            }
            Assert.True(Different(pictures[^1], pictures[0]) > 20);
            Assert.Equal(0, gpu.ErrorCount);

            byte[] Draw(float alpha)
            {
                presentation.Frame(world, alpha);
                renderer.Render(target, new CameraPose(new Vector3(0f, 1.6f, 0f), 0f, 0f), settings, readback);
                return (byte[])readback.Pixels.Clone();
            }
        }
        finally
        {
            Directory.Delete(folder, true);
        }

        static int Different(byte[] a, byte[] b)
        {
            var count = 0;
            for (var i = 0; i < a.Length; i += 4)
            {
                if (Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]) > 6)
                    count++;
            }
            return count;
        }
    }
}
