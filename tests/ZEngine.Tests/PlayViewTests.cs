using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Editor;
using ZEngine.Platform;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>What editor extensions see of a running game (<see cref="PlayView"/>): everything they need to show it, and no way to change it.</summary>
public sealed class PlayViewTests
{
    private const string SceneText = """
        entity.terrain.terrain.amplitude = 0
        entity.terrain.terrain.cell = 0.5
        entity.terrain.terrain.frequency = 0.35
        entity.terrain.terrain.octaves = 1
        entity.terrain.terrain.seed = 1
        entity.terrain.terrain.size = 64
        entity.rules.offscreen.materialize_radius = 4
        entity.rules.offscreen.abstract_radius = 5
        entity.near.transform.position = 1 0 0
        entity.near.creature.order = 0
        entity.near.creature.plan = games/Proto/assets/creatures/lizard.params
        entity.far.transform.position = 20 0 0
        entity.far.creature.order = 1
        entity.far.creature.plan = games/Proto/assets/creatures/lizard.params
        entity.den.transform.position = 22 0.2 0
        entity.den.offscreen_node.tag = den
        entity.post.transform.position = 22 0.2 9
        entity.post.offscreen_node.tag = waypoint
        """;

    /// <summary>What a game would declare for its tools.</summary>
    private interface ITally
    {
        int Count { get; }
    }

    private interface IUnused;

    private sealed class Tally : IWorldModule, ITally
    {
        public string Id => "test.tally";

        public int Count { get; private set; }

        public void Step(World world, InputFrame input) => Count++;

        public void Write(ParamWriter writer) => writer.Set("tally.count", Count);
    }

    private sealed class Session(World world) : IPlaySession
    {
        public bool Paused { get; set; }

        public long Tick => World.Tick;

        public World World { get; } = world;

        public IGame Game => FakeGame.Instance;

        public IFrameUi? GameUi => null;

        public void AddTo(Scene drawn)
        {
        }

        public Scene? OpenStreamed(ComposedScene scene, WorldFile? world) => null;

        public bool TakeEndRequest() => false;

        public void Update(Input input, CameraPose camera, PlayPicture picture, double deltaSeconds)
        {
        }

        public void Step()
        {
        }

        public void Apply(Renderer renderer)
        {
        }

        public CameraPose View(CameraPose fly, double deltaSeconds) => fly;

        public void Dispose() => World.Dispose();
    }

    private static Session NewSession()
    {
        var world = FakeGame.NewWorld(1);
        world.AddModule(CreatureField.Create(CreatureSetup.FromScene(TestScenes.Compose(SceneText), EngineScenes.Load)));
        world.AddModule(new Tally());
        world.Get<CreatureField>()!.Focus = _ => Vector3.Zero;
        for (var i = 0; i < 30; i++)
            world.Step(InputFrame.Neutral(FakeGame.Instance.Input));
        return new Session(world);
    }

    [Fact]
    public void ItShowsTheGraphBothFormsAndTheRadii()
    {
        using var session = NewSession();
        var view = new PlayView(session);
        var field = session.World.Get<CreatureField>()!;
        Assert.Equal((30L, 60, false), (view.Tick, view.TickRate, view.Paused));
        Assert.Equal(Vector3.Zero, view.Focus);
        Assert.Same(field.Offscreen, view.Offscreen);
        Assert.Equal((4f, 5f), (view.Offscreen!.MaterializeRadius, view.Offscreen.AbstractRadius));
        Assert.Equal(["entity.den", "entity.post"], view.Offscreen.Graph.Nodes.Select(node => node.Id));
        Assert.Equal(2, view.CreatureCount);
        var near = view.Creature(0);
        Assert.Equal((0, CreatureForm.Entity, "lizard", field.Creatures[0].Center), (near.Index, near.Form, near.Plan, near.Position));
        var far = view.Creature(1);
        Assert.Equal((CreatureForm.Abstract, field.PositionOf(1), field.TravelOf(1)), (far.Form, far.Position, far.Travel));
        Assert.Equal(0, far.Travel.To);
        // A single scene has no cells.
        Assert.Null(view.Stream);
        Assert.Empty(view.Cells);
    }

    [Fact]
    public void AGameShowsMoreThroughAnInterfaceOfItsOwnAndNothingElseGetsOut()
    {
        using var session = NewSession();
        var view = new PlayView(session);
        Assert.Equal(30, view.Read<ITally>()!.Count);
        Assert.Null(view.Read<IUnused>());
        Assert.Throws<ArgumentException>(() => view.Read<Tally>());
        Assert.Throws<ArgumentException>(() => view.Read<CreatureField>());
        Assert.Throws<ArgumentException>(() => view.Read<IWorldModule>());
        Assert.Throws<ArgumentException>(() => view.Read<IOffscreenDriver>());
        Assert.Throws<ArgumentException>(() => view.Read<IDisposable>());
        // Nothing public on the view hands out the world, a module or anything with a setter.
        var handedOut = typeof(PlayView).GetMembers().OfType<System.Reflection.PropertyInfo>().Select(property => property.PropertyType).ToArray();
        Assert.DoesNotContain(typeof(World), handedOut);
        Assert.DoesNotContain(typeof(CreatureField), handedOut);
        Assert.All(typeof(PlayView).GetProperties(), property => Assert.False(property.CanWrite));
        Assert.All(typeof(PlayCreature).GetProperties(), property => Assert.True(property.SetMethod == null || property.SetMethod.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(System.Runtime.CompilerServices.IsExternalInit))));
    }

    [Fact]
    public void ReadingEverythingLeavesTheStateAsItWas()
    {
        using var session = NewSession();
        var view = new PlayView(session);
        var before = session.World.ExportState();
        var graph = view.Offscreen!.Graph;
        _ = graph.Distance(0, 1) + graph.NextHop(1, 0) + graph.Nearest(Vector3.Zero);
        for (var i = 0; i < view.CreatureCount; i++)
            _ = view.Creature(i);
        _ = (view.Focus, view.Cells.Count, view.Stream, view.Read<ITally>()!.Count);
        Assert.Equal(before, session.World.ExportState());

        // And a world that was looked at goes on exactly like one that was not.
        using var other = NewSession();
        for (var i = 0; i < 120; i++)
        {
            session.World.Step(InputFrame.Neutral(FakeGame.Instance.Input));
            other.World.Step(InputFrame.Neutral(FakeGame.Instance.Input));
            _ = view.Creature(1);
            _ = view.Offscreen.Graph.Distance(1, 0);
        }
        Assert.Equal(other.World.ComputeHash(), session.World.ComputeHash());
    }
}
