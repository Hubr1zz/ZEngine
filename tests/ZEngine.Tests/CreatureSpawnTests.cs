using System.Numerics;
using ZEngine.Animation;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>Creatures of a <see cref="CreatureField"/> that come and go while the world runs, with the <see cref="HerdGame"/>.</summary>
public sealed class CreatureSpawnTests
{
    private const long Ticks = 1500;

    private static readonly HerdGame _game = new();

    /// <summary>Flat ground without anything that takes a body away.</summary>
    private static CreatureSetup Plain => HerdGame.Setup with { Terrain = new TerrainDesc { Seed = 1, Size = 12f, Cell = 0.5f }, Offscreen = null };

    private static World Run(World world, long ticks)
    {
        var input = InputFrame.Neutral(world.Layout);
        for (var i = 0L; i < ticks; i++)
            world.Step(input);
        return world;
    }

    [Fact]
    public void ASpawnedCreatureIsThereFromTheEndOfTheTickAndWalks()
    {
        using var world = _game.NewWorld(Plain);
        var field = world.Field;
        Assert.True(field.TrySpawn(new CreatureSpawn(0, new Vector2(2f, 2f), 0f), false, out var creature));
        Assert.Equal((2, 0), (creature.Index, field.Spawned.Length));
        Assert.False(field.IsAlive(creature));
        Assert.False(field.TryGet(creature, out _));
        Assert.Equal((CreatureForm.Gone, CreatureForm.Gone), (field.FormOf(creature), field.FormOf(creature.Index)));
        Assert.Throws<InvalidOperationException>(() => field.Creatures[creature]);
        Assert.Throws<InvalidOperationException>(() => field.PositionOf(creature));
        Assert.Equal(2, field.Creatures.Count());
        Run(world, 1);
        Assert.Equal([creature], field.Spawned.ToArray());
        Assert.True(field.IsEntity(creature));
        Assert.Equal(3, field.Count);
        var start = field.PositionOf(creature);
        Assert.InRange(Vector3.Distance(start, new Vector3(2f, 0f, 2f)), 0f, 0.4f);
        Run(world, 240);
        Assert.Empty(field.Spawned.ToArray());
        Assert.True(field.Creatures[creature].Supported);
        Assert.True(Vector3.Distance(field.PositionOf(creature), start) > 0.5f);
        // The very way it would have gone had it been there from the start.
        using var other = _game.NewWorld(Plain with { Spawns = Plain.Spawns.Add(new CreatureSpawn(0, new Vector2(2f, 2f), 0f)) });
        Run(other, 240);
        Assert.Equal(other.Field.PositionOf(creature), field.PositionOf(creature));
    }

    [Fact]
    public void ASpawnedWalkerFindsItsWay()
    {
        // No creature searched before, so the tables of its plan are not there either.
        var setup = HerdGame.Setup with { Offscreen = null };
        using var world = _game.NewWorld(setup with { Nav = setup.Nav! with { Walkers = [] } });
        var field = world.Field;
        // Its corner (3, 3) is behind the block.
        Assert.True(field.TrySpawn(new CreatureSpawn(0, new Vector2(-2.5f, -1f), 0f), true, out _));
        Assert.True(field.TrySpawn(new CreatureSpawn(0, new Vector2(-2.5f, 1f), 0f), true, out var second));
        Run(world, 1);
        var walker = world.Nav.WalkerOf(second)!;
        Assert.Equal([2, 3], world.Nav.Walkers.Select(each => each.Creature.Index));
        Assert.False(walker.Home.IsNone);
        for (var i = 0; i < 1800 && !world.Nav.Arrived(walker, field.Creatures[second], 0.4f); i++)
            Run(world, 1);
        Assert.InRange(Vector3.Distance(field.PositionOf(second), HerdBrain.Corners[3]), 0f, 1f);
    }

    [Fact]
    public void ASpawnedCreatureGivesUpItsBodyAndGetsItBack()
    {
        using var world = _game.NewWorld(HerdGame.Setup);
        var field = world.Field;
        var focus = new Vector3(-4.5f, 0f, -4.5f);
        field.Focus = _ => focus;
        Assert.True(field.TrySpawn(new CreatureSpawn(1, new Vector2(3f, 3f), 0f), true, out var creature));
        Run(world, 1);
        Assert.Equal(CreatureForm.Entity, field.FormOf(creature));
        Run(world, 1);
        Assert.Equal(CreatureForm.Abstract, field.FormOf(creature));
        Run(world, 200);
        Assert.True(field.TravelOf(creature).From >= 0);
        focus = field.PositionOf(creature);
        Run(world, 2);
        Assert.Equal(CreatureForm.Entity, field.FormOf(creature));
        Run(world, 60);
        Assert.True(field.Creatures[creature].Supported);
    }

    [Fact]
    public void ARemovedCreatureIsGoneAndItsHandleNeverReachesTheNextOne()
    {
        using var world = _game.NewWorld(Plain);
        var field = world.Field;
        var old = field.Find("entity.second");
        Assert.Equal(1, old.Index);
        Run(world, 30);
        Assert.Equal(30, world.Herd.AgeOf(old));
        var place = field.PositionOf(old);
        Assert.True(field.Remove(old));
        Assert.False(field.Remove(old));
        // Until the tick ends it still has its slot, but it is not in the world any more.
        Assert.Equal((CreatureForm.Gone, true, place), (field.FormOf(old), field.IsAlive(old), field.PositionOf(old)));
        Assert.True(field.TrySpawn(new CreatureSpawn(0, new Vector2(3f, 0f), 0f), true, out var other));
        Assert.Equal(2, other.Index);
        Run(world, 1);
        Assert.Equal([old], field.Removed.ToArray());
        Assert.Equal((CreatureForm.Gone, false, Handle.None), (field.FormOf(1), field.IsAlive(old), field.HandleAt(1)));
        Assert.Null(world.Nav.WalkerOf(old));
        Assert.Equal([other], world.Nav.Walkers.Select(walker => walker.Creature));
        Assert.Equal(Handle.None, field.Find("entity.second"));
        Assert.Throws<InvalidOperationException>(() => field.Creatures[old]);
        Assert.Throws<InvalidOperationException>(() => field.Creatures[1]);
        Assert.Equal((2, 3), (field.Creatures.Count(), field.Creatures.Length));

        Assert.True(field.TrySpawn(new CreatureSpawn(1, new Vector2(0f, 4f), 0f), false, out var next));
        Assert.Equal(new Handle(1, 3), next);
        Run(world, 1);
        Assert.Equal((CreatureForm.Gone, CreatureForm.Entity), (field.FormOf(old), field.FormOf(next)));
        Assert.False(field.IsFrozen(old) || field.IsEntity(old) || field.TryGet(old, out _));
        Assert.Null(world.Nav.WalkerOf(old));
        Assert.Null(world.Nav.WalkerOf(next));
        Assert.Equal(0, world.Herd.AgeOf(next));
        Assert.Equal((2, 1), (world.Herd.Came, world.Herd.Went));
    }

    [Fact]
    public void ACreatureThatIsStillSpawningCanBeGivenUp()
    {
        using var world = _game.NewWorld(Plain);
        var field = world.Field;
        Assert.True(field.TrySpawn(new CreatureSpawn(0, Vector2.Zero, 0f), true, out var creature));
        Assert.True(field.Remove(creature));
        Assert.False(field.Remove(creature));
        Run(world, 1);
        Assert.Equal((2, 0, 0), (field.Count, field.Spawned.Length, field.Removed.Length));
        Assert.Single(world.Nav.Walkers);
    }

    [Fact]
    public void AFullFieldRefuses()
    {
        using var world = _game.NewWorld(Plain);
        var field = world.Field;
        for (var i = 2; i < HerdGame.Capacity; i++)
            Assert.True(field.TrySpawn(new CreatureSpawn(0, new Vector2(i - 5f, 4f), 0f), false, out _));
        Assert.False(field.TrySpawn(new CreatureSpawn(0, Vector2.Zero, 0f), false, out var refused));
        Assert.Equal(Handle.None, refused);
        Run(world, 1);
        Assert.Equal((HerdGame.Capacity, HerdGame.Capacity), (field.Count, field.Capacity));
        Assert.Throws<ArgumentException>(() => field.TrySpawn(new CreatureSpawn(2, Vector2.Zero, 0f), false, out _));
        Assert.Throws<ArgumentException>(() => field.TrySpawn(new CreatureSpawn(0, new Vector2(float.NaN, 0f), 0f), false, out _));
    }

    private sealed class SpawnsInAct(bool removes) : ICreatureDriver
    {
        private CreatureField? _field;

        public void Think(CreatureField field, World world, InputFrame input) => _field = field;

        public Vector3 Act(Handle creature, ISurfaceQuery query)
        {
            if (removes)
                _field!.Remove(creature);
            else
                _field!.TrySpawn(default, false, out _);
            return Vector3.Zero;
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public void ActMayNeitherSpawnNorRemove(int parallelism, bool removes)
    {
        using var world = new HerdGame(parallelism).NewWorld(Plain);
        world.Field.Driver = new SpawnsInAct(removes);
        Assert.Throws<InvalidOperationException>(() => Run(world, 1));
    }

    /// <summary>Removes the creature in the question it is asked, whichever of them it is.</summary>
    private sealed class RemovesWhenAsked(string question) : IOffscreenDriver
    {
        public int Abstracted(CreatureField field, World world, Handle creature, int toward) => Answer(field, creature, nameof(Abstracted), 100_000);

        public OffscreenMove Decide(CreatureField field, World world, Handle creature, int node) => Answer(field, creature, nameof(Decide), OffscreenMove.Stay);

        public OffscreenOutcome Meet(CreatureField field, World world, Handle first, Handle second) => Answer(field, second, nameof(Meet), OffscreenOutcome.Stay);

        public void Materialized(CreatureField field, World world, Handle creature) => Answer(field, creature, nameof(Materialized), 0);

        private T Answer<T>(CreatureField field, Handle creature, string asked, T answer)
        {
            if (asked == question)
                Assert.True(field.Remove(creature));
            return answer;
        }
    }

    [Theory]
    [InlineData("Abstracted", 0)]
    [InlineData("Decide", 0)]
    [InlineData("Meet", 1)]
    [InlineData("Materialized", 0)]
    public void AGameMayRemoveACreatureInTheQuestionsAboutIt(string question, int left)
    {
        var offscreen = HerdGame.Setup.Offscreen!;
        // One node, so all of them meet there.
        var graph = new OffscreenGraph([offscreen.Graph.Nodes[0]], []);
        using var world = _game.NewWorld(Plain with { Offscreen = offscreen with { Graph = graph } });
        var focus = new Vector3(-100f, 0f, 0f);
        world.Field.Focus = _ => focus;
        world.Field.OffscreenDriver = new RemovesWhenAsked(question);
        for (var i = 0; i < 60; i++)
        {
            if (i == 40)
                focus = graph.Nodes[0].Position;
            Run(world, 1);
            using var loaded = _game.ImportState(world.ExportState());
            Assert.Equal(world.ExportState(), loaded.ExportState());
        }
        Assert.Equal(left, world.Field.Count);
        Assert.Equal(2 - left, world.Herd.Went);
    }

    [Fact]
    public void AHerdThatComesAndGoesGivesTheSameStateOnAnyNumberOfShards()
    {
        using var first = Run(_game.CreateWorld(3, 60), Ticks);
        using var second = Run(_game.CreateWorld(3, 60), Ticks);
        using var sharded = Run(new HerdGame(4).CreateWorld(3, 60), Ticks);
        Assert.Equal(first.ComputeHash(), second.ComputeHash());
        Assert.Equal(first.ExportState(), sharded.ExportState());
        // The run does what the test is about.
        Assert.True(first.Herd is { Came: > 30, Went: > 30, Refused: > 0 }, $"{first.Herd.Came} came, {first.Herd.Went} went, {first.Herd.Refused} refused");
        Assert.Contains(first.Field.Creatures.Select((_, slot) => first.Field.HandleAt(slot)), handle => handle.Generation > 3);
    }

    [Fact]
    public void AHerdContinuedFromItsStateEndsTheSame()
    {
        long[] saves = [0, 1, 77, 400, 811, 1200];
        var (abstracts, walkers, free) = (0, 0, 0);
        using (var world = _game.CreateWorld(3, 60))
        {
            foreach (var save in saves)
            {
                Run(world, save - world.Tick);
                var slots = Enumerable.Range(0, world.Field.Creatures.Length).ToArray();
                abstracts += slots.Count(slot => world.Field.FormOf(slot) == CreatureForm.Abstract);
                free += slots.Count(slot => world.Field.HandleAt(slot).IsNone);
                walkers += world.Nav.Walkers.Count(walker => walker.Creature.Generation > 1);
            }
        }
        Assert.True(abstracts > 0 && walkers > 0 && free > 0, $"{abstracts} abstract, {walkers} spawned walkers and {free} free slots in the saved ticks");
        new StateContract(_game).Check("herd", () => _game.CreateWorld(3, 60), _ => InputFrame.Neutral(_game.Input), Ticks, saves, _game.Bind);
    }

    /// <summary>Requests made between two ticks (by a tool, say) wait for the end of the next one and are part of the state.</summary>
    [Fact]
    public void AHerdContinuedWithWaitingRequestsEndsTheSame()
    {
        using var straight = Run(_game.CreateWorld(3, 60), 400);
        var field = straight.Field;
        while (field.Count > HerdGame.Capacity - 3)
        {
            field.Remove(field.HandleAt(field.Creatures.Length - 1));
            Run(straight, 1);
        }
        Assert.True(field.TrySpawn(new CreatureSpawn(1, new Vector2(1.5f, 2f), 0.3f), true, out _));
        Assert.True(field.TrySpawn(new CreatureSpawn(0, new Vector2(2.5f, 2f), 0.1f), false, out var given));
        Assert.True(field.Remove(given));
        Assert.True(field.Remove(Enumerable.Range(0, field.Creatures.Length).Select(field.HandleAt).First(handle => !handle.IsNone)));
        var text = straight.ExportState();
        foreach (var line in new[] { "phase = free", "phase = spawning", "phase = removing", "form = gone", "spawn.walker = 1" })
            Assert.Contains($".{line}\n", text);
        using var loaded = _game.ImportState(text);
        _game.Bind(loaded);
        Assert.Equal(text, loaded.ExportState());
        for (var i = 0; i < 300; i++)
            Assert.Equal(Run(straight, 1).ComputeHash(), Run(loaded, 1).ComputeHash());
    }

    [Theory]
    [InlineData("creature.2.spawn.plan = 1", "creature.2.spawn.plan = 2")]
    [InlineData("creature.2.spawn.walker = 1\n", "")]
    [InlineData("creature.slot.2.phase = spawning", "creature.slot.2.phase = alive")]
    [InlineData("creature.0.form = gone", "creature.0.form = entity")]
    [InlineData("creature.1.form = entity", "creature.1.form = gone")]
    [InlineData("creature.capacity = 10", "creature.capacity = 2000")]
    [InlineData("creature.capacity = 10", "creature.capacity = 2")]
    [InlineData("nav.walker.0.creature = 1:1", "nav.walker.0.creature = 1:3")]
    [InlineData("nav.walker.0.creature = 1:1", "nav.walker.0.creature = 2:1")]
    [InlineData("nav.walker.0.creature = 1:1", "nav.walker.0.creature = 1")]
    [InlineData("nav.walker.0.creature = 1:1", "nav.walker.0.creature = none")]
    public void ADamagedStateIsRefused(string from, string to)
    {
        using var world = _game.NewWorld(Plain);
        world.Field.TrySpawn(new CreatureSpawn(1, Vector2.One, 0f), true, out _);
        world.Field.Remove(Handle.First);
        var text = world.ExportState();
        _game.ImportState(text).Dispose();
        Assert.Contains(from, text);
        Assert.Throws<FormatException>(() => _game.ImportState(text.Replace(from, to)).Dispose());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void TicksWithoutComingAndGoingDoNotAllocate(int parallelism)
    {
        // No navigation: a walker that starts a new search allocates, whoever it is.
        using var world = new HerdGame(parallelism).NewWorld(Plain with { Nav = null }, 3, churn: 20);
        Run(world, 600);
        Assert.True(world.Herd.Went > 10);
        world.Herd.Churn = 0;
        Run(world, 10);
        var input = InputFrame.Neutral(world.Layout);
        Assert.Equal(0.0, ManagedAllocation.PerFrame(300, _ => world.Step(input)));
    }

    /// <summary>On the solids of a streamed world, where the ground under a new creature comes with the cells.</summary>
    [Fact]
    public void AStreamedWorldTakesCreaturesWhileItRuns()
    {
        using var rooms = OpenWorld.Rooms();
        var expected = Streamed(new HerdGame(), false);
        Assert.Equal(expected, Streamed(new HerdGame(4), false));
        Assert.Equal(expected, Streamed(new HerdGame(), true));

        string Streamed(HerdGame game, bool saves)
        {
            var world = game.NewWorld(new CreatureSetup(null, [EngineScenes.Lizard], [new CreatureSpawn(0, new Vector2(-4f, 1f), 0f)], new NavSetup(new NavBuildParams(), new NavBudgetParams(2000, 400, 100), []), null, 4));
            world.AddModule(new WorldStream(OpenWorld.ThreeRooms));
            Bind(world);
            Run(world, 60);
            Assert.True(world.Field.TrySpawn(new CreatureSpawn(0, new Vector2(-2f, -1f), 1f), false, out var circling));
            Assert.True(world.Field.TrySpawn(new CreatureSpawn(0, new Vector2(-4f, -1f), 0f), true, out var walker));
            world.Field.Remove(Handle.First);
            for (var part = 0; part < 4; part++)
            {
                if (saves)
                {
                    var text = world.ExportState();
                    world.Dispose();
                    world = game.ImportState(text);
                    Bind(world);
                    Assert.Equal(text, world.ExportState());
                }
                Run(world, 1 + part * 100);
            }
            Assert.True(world.Field.Creatures[circling].Supported);
            Assert.True(Vector3.Distance(world.Field.PositionOf(walker), new Vector3(-4f, 0f, -1f)) > 1f, $"the walker is at {world.Field.PositionOf(walker)}");
            var end = world.ExportState();
            world.Dispose();
            return end;

            void Bind(World streamed)
            {
                game.Bind(streamed);
                streamed.Get<WorldStream>()!.Bind(streamed, rooms.Cells, _ => new Vector3(-3f, 1f, 0f));
            }
        }
    }

    [Fact]
    public void RigsFollowTheCreaturesOfTheirSlots()
    {
        using var world = _game.NewWorld(Plain);
        var field = world.Field;
        CreatureRigParams[] rigs = [.. new[] { EngineScenes.LizardFile, EngineScenes.HexapodFile }.Select((file, i) => CreatureRigParams.FromFile(EngineScenes.Load(file), field.Plans[i]))];
        var animator = new CreatureAnimator(field, rigs, AnimationBudgetParams.Unlimited, 1);

        void Tick()
        {
            Run(world, 1);
            animator.Tick(world.Tick, world.TickSeconds);
        }

        Tick();
        Assert.Equal((2, 2), (animator.Rigs.Count, animator.Evaluations));
        field.Remove(Handle.First);
        field.TrySpawn(new CreatureSpawn(1, new Vector2(3f, 3f), 0f), false, out _);
        Tick();
        Assert.Equal([false, true, true], animator.Rigs.Select(rig => rig.Visible));
        Assert.Equal(3, animator.Lods.Length);
        field.TrySpawn(new CreatureSpawn(1, new Vector2(-3f, 3f), 0f), false, out _);
        Tick();
        Assert.All(animator.Rigs, rig => Assert.True(rig.Visible));
        Assert.Equal("hexapod", animator.Rigs[0].Plan.Name);
        // An animator that starts with an empty slot, as after a state was read.
        field.Remove(field.HandleAt(0));
        Run(world, 1);
        animator = new CreatureAnimator(field, rigs, AnimationBudgetParams.Unlimited, 1);
        animator.Tick(world.Tick, world.TickSeconds);
        Assert.Equal([false, true, true], animator.Rigs.Select(rig => rig.Visible));
        field.Remove(field.HandleAt(1));
        field.Remove(field.HandleAt(2));
        Tick();
        Assert.Equal(0, animator.Evaluations);
        Assert.DoesNotContain(animator.Rigs, rig => rig.Visible);
    }

    [Fact]
    public void ACreatureSceneGivesHandlesByItsEntityIds()
    {
        var scene = EngineScenes.Scene("nav_room");
        using var world = EngineScenes.FieldWorld(EngineScenes.Setup(scene));
        Assert.Equal(Handle.First, world.Field.Find("entity.lizard"));
        using var loaded = FakeGame.Import(world.ExportState());
        Assert.Equal(Handle.First, loaded.Field.Find(new EntityRef("entity.lizard")));
        Assert.Equal(Handle.None, loaded.Field.Find(default(EntityRef)));
    }
}
