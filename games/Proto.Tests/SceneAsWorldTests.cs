using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Games.Proto.Tests;

/// <summary>
/// The game's creature scenes opened as a world of one region (<see cref="SingleRegion"/>): what holds in a scene must hold
/// in a world (docs/场景与世界合一.md). Their ground is a terrain, which the world's stream answers for; the creatures then
/// live the same to the bit, so the two states differ only by what a world of regions has besides.
/// </summary>
public sealed class SceneAsWorldTests
{
    private const int Ticks = 300;

    /// <summary>A creature this far below where it began has no ground (m); on the ground of these scenes none gets a metre down.</summary>
    private const float Fallen = 5f;

    [Theory]
    [InlineData("lizard")]
    [InlineData("creatures")]
    public void TheCreaturesOfASceneLiveTheSameWhenItIsOpenedAsAWorld(string scene)
    {
        IGame game = TestGame.Game;
        var folder = Path.Combine(Path.GetTempPath(), "zengine-tests", $"as-world-{Guid.NewGuid():N}");
        try
        {
            var path = Path.Combine(CreatureScenes.Root, game.Scenes[scene]);
            var (file, composed) = SingleRegion.Open(path, PrefabLibrary.Scan(CreatureScenes.Registry, Path.Combine(CreatureScenes.Root, game.AssetRoot)), CreatureScenes.Root, TextWriter.Null);
            var content = WorldContent.Open(file, composed, CreatureScenes.Root, folder, TextWriter.Null);
            using var queue = new LoadQueue();
            using var cells = new CellSource(content, queue, TextWriter.Null);
            using var whole = game.CreateSceneWorld(CreatureScenes.GameScene(scene), 1, FixedTimestep.DefaultTickRate, CreatureScenes.Load);
            using var world = game.CreateSceneWorld(composed, file, 1, FixedTimestep.DefaultTickRate, CreatureScenes.Load);
            var stream = new WorldStream(game.Scenes[scene]);
            world.AddModule(stream);
            stream.Bind(world, cells, game.Focus);

            var field = world.Get<CreatureField>()!;
            Assert.True(field.IsStreamed && field.HasTerrain);
            var start = field.Creatures.Select(creature => creature.Center.Y).ToArray();
            var input = InputFrame.Neutral(TestGame.Layout);
            for (var tick = 1; tick <= Ticks; tick++)
            {
                whole.Step(input);
                world.Step(input);
                for (var i = 0; i < start.Length; i++)
                    Assert.True(start[i] - field.Creatures[i].Center.Y < Fallen, $"creature {i} fell through the ground at tick {tick}");
                if (tick % 50 == 0)
                    Assert.Equal(WithoutStream(whole.ExportState()), WithoutStream(world.ExportState()));
            }
            Assert.Same(stream, field.Surface);
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
    }

    // The state without what only a world of regions has: its stream module and the mark of it in the field.
    private static string WithoutStream(string state) => string.Join('\n', state.Split('\n').Where(line => !line.StartsWith("stream.", StringComparison.Ordinal) && !line.StartsWith("field.ground", StringComparison.Ordinal) && !line.StartsWith("world.modules", StringComparison.Ordinal)));
}
