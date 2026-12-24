using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

/// <summary>The game's data files fit together: behaviors name existing bodies, every scene builds a world that round trips.</summary>
public sealed class GameFileTests
{
    private static string Asset(string folder) => Path.Combine(CreatureScenes.Root, "games", "Proto", "assets", folder);

    [Fact]
    public void EveryBehaviorNamesTheBodyOfACreatureFile()
    {
        var bodies = Directory.GetFiles(Asset("creatures"), "*.params").Select(path => CreaturePlan.FromFile(ParamFile.Load(path))).ToDictionary(plan => plan.Name, StringComparer.Ordinal);
        var behaviors = Directory.GetFiles(Asset("behaviors"), "*.params");
        Assert.NotEmpty(behaviors);
        foreach (var path in behaviors)
        {
            var file = ParamFile.Load(path);
            var body = Behavior.BodyOf(file);
            Assert.True(body != null, $"{Path.GetFileName(path)}: no behavior.body");
            Assert.True(bodies.ContainsKey(body), $"{Path.GetFileName(path)}: behavior.body = {body} matches no creature.name under creatures/");
            _ = Behavior.FromFile(file, body);
        }
    }

    [Fact]
    public void ABehaviorForAnotherBodyIsRejected()
    {
        var file = CreatureScenes.Load(CreatureScenes.BehaviorOf(CreatureScenes.Hexapod));
        Assert.Throws<FormatException>(() => Behavior.FromFile(file, "lizard"));
        var scene = CreatureScenes.Scene("lizard_flat", extra: $"entity.lizard.behavior.source = {CreatureScenes.BehaviorOf(CreatureScenes.Snake)}");
        Assert.Throws<FormatException>(() => CreatureScenes.Setup(scene));
        // One body, two behaviors: the world keeps one per body.
        var second = CreatureScenes.Creature("second", CreatureScenes.Lizard, 1, 0f, 0f).Replace(CreatureScenes.BehaviorOf(CreatureScenes.Lizard), CreatureScenes.BehaviorOf(CreatureScenes.Snake));
        var error = Assert.Throws<FormatException>(() => CreatureScenes.Setup(CreatureScenes.Scene("lizard_flat", extra: second)));
        Assert.Contains("entity.second", error.Message);
    }

    [Fact]
    public void EverySceneBuildsAWorldThatRoundTrips()
    {
        var game = TestGame.Game;
        Assert.NotEmpty(game.Scenes);
        foreach (var name in game.Scenes.Keys)
        {
            using var world = game.CreateSceneWorld(CreatureScenes.GameScene(name), 1, FixedTimestep.DefaultTickRate, CreatureScenes.Load);
            SimTestInputs.Run(world, 30);
            var text = world.ExportState();
            using var imported = game.ImportState(text);
            Assert.Equal(text, imported.ExportState());
            Assert.NotEmpty(game.Describe(world));
            Assert.NotNull(game.Player(world));
        }
    }

    [Fact]
    public void AnEditedBehaviorReloadsIntoTheWorldAndItsState()
    {
        var game = TestGame.Game;
        using var world = game.CreateSceneWorld(CreatureScenes.GameScene("lizard"), 1, FixedTimestep.DefaultTickRate, CreatureScenes.Load);
        var path = CreatureScenes.BehaviorOf(CreatureScenes.Lizard);
        var text = File.ReadAllText(Path.Combine(CreatureScenes.Root, path)).Replace("behavior.ai.goal_radius = 0.4", "behavior.ai.goal_radius = 0.9", StringComparison.Ordinal);
        Assert.True(ParamFile.TryParse(text, out var edited, out _));
        Assert.True(game.Reload(world, path, edited));
        Assert.Equal(0.9f, world.Brain.Behaviors[0].GoalRadius);
        Assert.Contains("proto.behavior.0.ai.goal_radius = 0.9\n", world.ExportState());
        Assert.False(game.Reload(world, CreatureScenes.Lizard, CreatureScenes.Load(CreatureScenes.Lizard)), "body files are the host's to reload");
    }
}
