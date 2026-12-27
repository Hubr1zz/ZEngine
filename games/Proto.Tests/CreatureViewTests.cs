using System.Numerics;
using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

/// <summary>Creatures that come and go while the world runs, as the runtime draws them.</summary>
public sealed class CreatureViewTests
{
    private static void Step(World world) => world.Step(InputFrame.Neutral(TestGame.Layout));

    [Fact]
    public void ABodyGoesFromACreatureThatLeftToOneOfTheSamePlan()
    {
        using var world = CreatureScenes.Setup(CreatureScenes.Scene("lizard_flat", extra: CreatureScenes.MoreBodies)).Setup.CreateWorld(1, FixedTimestep.DefaultTickRate);
        var field = world.Field;
        // One each for the lizard, the hexapod and the snake, and a spare lizard.
        var bodies = new CreatureBodies([0, 1, 2, 0], field.Capacity);
        bodies.Follow(field);
        Assert.Equal([0, 1, 2], new[] { bodies.Of(0), bodies.Of(1), bodies.Of(2) });
        Assert.True(bodies.IsNew(0) && !bodies.IsNew(3) && bodies.IsFree(3));

        // In one tick the lizard goes and two come: the first gets the spare or the freed one, never the hexapod's.
        field.Remove(Handle.First);
        Assert.True(field.TrySpawn(new CreatureSpawn(0, new Vector2(2f, 2f), 0f), false, out var second));
        Assert.True(field.TrySpawn(new CreatureSpawn(0, new Vector2(3f, 2f), 0f), false, out var third));
        Step(world);
        bodies.Follow(field);
        Assert.Equal((-1, 0, 3, 0), (bodies.Of(0), bodies.Of(second.Index), bodies.Of(third.Index), bodies.Undrawn));
        Assert.True(bodies.IsNew(0) && bodies.IsNew(3) && !bodies.IsNew(1));
        bodies.Follow(field);
        Assert.False(bodies.IsNew(0) || bodies.IsNew(3));

        // Slot 0 now holds a hexapod; the only hexapod body is taken until its creature goes.
        Assert.True(field.TrySpawn(new CreatureSpawn(1, new Vector2(-2f, 2f), 0f), false, out var hexapod));
        Assert.Equal(0, hexapod.Index);
        Step(world);
        bodies.Follow(field);
        Assert.Equal((-1, 1), (bodies.Of(0), bodies.Undrawn));
        field.Remove(field.HandleAt(1));
        Step(world);
        bodies.Follow(field);
        Assert.Equal((1, -1, 0), (bodies.Of(0), bodies.Of(1), bodies.Undrawn));
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void TheViewDrawsWhoeverIsThere()
    {
        var host = new SceneHost(TestGame.Game, CreatureScenes.Root);
        var view = CreatureView.Load(CreatureScenes.Root, TestGame.Game, host, "lizard", 1);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, 64, 36);
        using var renderer = new Renderer(gpu, view.Scene, target.Format, TextWriter.Null);
        using var world = view.CreateWorld(1, FixedTimestep.DefaultTickRate);
        var field = world.Field;

        // Middle of the bone boxes that are shown, or null.
        Vector3? Shown()
        {
            view.Apply(renderer, world, 1f);
            renderer.Render(target, view.Scene.DefaultCamera(), new RenderSettings { ProbeEnabled = false }, null);
            var bone = view.Scene.Meshes.FindIndex(mesh => mesh.Name == "creature.bone");
            var places = view.Scene.Instances.Where(instance => instance.MeshIndex == bone && instance.World.M44 != 0f && instance.World.GetDeterminant() != 0f).Select(instance => instance.World.Translation).ToList();
            return places.Count == 0 ? null : places.Aggregate(Vector3.Zero, (sum, place) => sum + place) / places.Count;
        }

        void Tick()
        {
            Step(world);
            view.AfterTick(world);
        }

        Tick();
        Assert.InRange(Vector3.Distance(Shown()!.Value, field.PositionOf(0)), 0f, 0.5f);
        field.Remove(Handle.First);
        Tick();
        Assert.Null(Shown());
        Assert.True(field.TrySpawn(new CreatureSpawn(0, new Vector2(3f, 3f), 0f), false, out var next));
        Tick();
        Assert.InRange(Vector3.Distance(Shown()!.Value, field.PositionOf(next)), 0f, 0.5f);
        // More than there are bodies for: simulated, not drawn, and nothing breaks.
        Assert.True(field.TrySpawn(new CreatureSpawn(0, new Vector2(-3f, -3f), 0f), false, out _));
        Tick();
        Assert.InRange(Vector3.Distance(Shown()!.Value, field.PositionOf(next)), 0f, 0.5f);
        // A restart begins with the creatures of the scene again.
        using var again = view.CreateWorld(1, FixedTimestep.DefaultTickRate);
        view.Apply(renderer, again, 1f);
        Assert.InRange(Vector3.Distance(view.Scene.Instances.First(instance => instance.World.GetDeterminant() != 0f && view.Scene.Meshes[instance.MeshIndex].Name == "creature.bone").World.Translation, again.Field.PositionOf(0)), 0f, 1f);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void TheCreaturesPushGrassAndWaterWithoutTheGame()
    {
        var host = new SceneHost(TestGame.Game, CreatureScenes.Root);
        var view = CreatureView.Load(CreatureScenes.Root, TestGame.Game, host, "creatures", 1);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, 64, 36);
        using var renderer = new Renderer(gpu, view.Scene, target.Format, TextWriter.Null);
        using var world = view.CreateWorld(1, FixedTimestep.DefaultTickRate);
        var field = world.Field;
        Step(world);
        view.AfterTick(world);
        view.Apply(renderer, world, 1f);
        renderer.Render(target, view.Scene.DefaultCamera(), new RenderSettings { ProbeEnabled = false }, null);
        var movers = renderer.GpuDriven.Movers;
        Assert.Equal(Math.Min(field.Creatures.Length, PresentationMovers.Max), movers.Count);
        // The player's creature leads (the grass window follows it), the others come nearest first.
        var steered = field.Creatures[((IGame)TestGame.Game).PlayerCreature(world)!.Value];
        var player = steered.Center;
        // Its sphere holds the whole body: every chunk with its radius.
        for (var i = 0; i < steered.Body.Count; i++)
            Assert.True(Vector3.Distance(steered.Body.Chunks[i].Position, new Vector3(movers[0].X, movers[0].Y, movers[0].Z)) + steered.Plan.Chunks[i].Radius <= movers[0].W + 1e-4f, $"chunk {i} is outside the mover");
        Assert.True(movers[0].W < 1f, $"radius {movers[0].W}");
        // The spheres' middles are not exactly the creatures': half a body of slack.
        for (var i = 2; i < movers.Count; i++)
            Assert.True(Vector3.Distance(player, new Vector3(movers[i].X, movers[i].Y, movers[i].Z)) >= Vector3.Distance(player, new Vector3(movers[i - 1].X, movers[i - 1].Y, movers[i - 1].Z)) - 0.5f);
        Assert.Equal(0, gpu.ErrorCount);
    }
}
