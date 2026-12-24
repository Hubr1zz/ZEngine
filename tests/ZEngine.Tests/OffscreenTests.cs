using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>
/// The abstract form of creatures (docs/引擎MVP架构.md 第 3 节) on a terrain, without a game: building the node graph,
/// whose turn it is, where a body is put, what a game is asked, and the state text.
/// </summary>
public sealed class OffscreenTests(ITestOutputHelper output)
{
    /// <summary>Goes on to a neighbor drawn from the world's generator, or stays; writes down what it was asked.</summary>
    private sealed class Rules : IOffscreenDriver
    {
        public bool Roams { get; init; }

        /// <summary>Writes nothing down (for measuring).</summary>
        public bool Quiet { get; init; }

        public int Speed { get; init; } = 1_000_000;

        public OffscreenOutcome Outcome { get; set; } = OffscreenOutcome.Stay;

        public List<(long Tick, int Creature)> Decisions { get; } = [];

        public List<(int First, int Second)> Meetings { get; } = [];

        public List<int> Materialized { get; } = [];

        public int Abstracted(CreatureField field, World world, Handle creature, int toward) => Speed;

        public OffscreenMove Decide(CreatureField field, World world, Handle creature, int node)
        {
            if (!Quiet)
                Decisions.Add((world.Tick, creature.Index));
            var edges = field.Offscreen!.Graph.Edges(node);
            if (!Roams || edges.Length == 0)
                return OffscreenMove.Stay;
            return new OffscreenMove(edges[(int)(world.NextUInt64() % (ulong)edges.Length)].To, 2000);
        }

        public OffscreenOutcome Meet(CreatureField field, World world, Handle first, Handle second)
        {
            if (!Quiet)
                Meetings.Add((first.Index, second.Index));
            return Outcome;
        }

        void IOffscreenDriver.Materialized(CreatureField field, World world, Handle creature) => Materialized.Add(creature.Index);
    }

    private static readonly Vector3 Away = new(1000f, 0f, 0f);

    private Vector3 _focus = Away;

    private static string V(Vector3 v) => string.Create(CultureInfo.InvariantCulture, $"{v.X} {v.Y} {v.Z}");

    /// <summary>Scene text: a terrain, creatures and nodes at the given places, and the component that turns the abstract form on.</summary>
    private static string SceneText(IReadOnlyList<Vector3> creatures, IReadOnlyList<Vector3> nodes, float amplitude = 0f, string extra = "")
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"entity.terrain.terrain.amplitude = {amplitude}\nentity.terrain.terrain.cell = 0.5\nentity.terrain.terrain.frequency = 0.35\nentity.terrain.terrain.octaves = 1\nentity.terrain.terrain.seed = 1\nentity.terrain.terrain.size = 64\n");
        text.Append("entity.rules.offscreen.materialize_radius = 6\nentity.rules.offscreen.abstract_radius = 8\nentity.rules.offscreen.interval = 10\nentity.rules.offscreen.meet_distance = 1\n");
        for (var i = 0; i < creatures.Count; i++)
            text.Append(CultureInfo.InvariantCulture, $"entity.c{i:D3}.transform.position = {V(creatures[i])}\nentity.c{i:D3}.creature.order = {i}\nentity.c{i:D3}.creature.plan = {EngineScenes.LizardFile}\n");
        for (var i = 0; i < nodes.Count; i++)
            text.Append(CultureInfo.InvariantCulture, $"entity.n{i:D3}.transform.position = {V(nodes[i])}\nentity.n{i:D3}.offscreen_node.tag = waypoint\n");
        return TestScenes.Edit(text.ToString(), extra);
    }

    private World NewWorld(string sceneText, Rules rules, ulong seed = 1)
    {
        var world = EngineScenes.FieldWorld(CreatureSetup.FromScene(TestScenes.Compose(sceneText), EngineScenes.Load), seed);
        return Attach(world, rules);
    }

    private World Attach(World world, Rules rules)
    {
        var field = world.Get<CreatureField>()!;
        field.OffscreenDriver = rules;
        field.Focus = _ => _focus;
        return world;
    }

    private static void Run(World world, int ticks)
    {
        for (var i = 0; i < ticks; i++)
            world.Step(InputFrame.Neutral(FakeGame.Instance.Input));
    }

    private static Vector3[] Ring(int count, float radius) => [.. Enumerable.Range(0, count).Select(i => new Vector3(MathF.Round(radius * MathF.Cos(i * MathF.Tau / count), 2), 0f, MathF.Round(radius * MathF.Sin(i * MathF.Tau / count), 2)))];

    [Fact]
    public void AGraphIsBuiltOnlyWithTheComponentAndJoinsEveryNodeOfASceneWithoutRegions()
    {
        var nodes = new Vector3[] { new(0f, 1f, 0f), new(3f, 1f, 0f), new(3f, 1f, 4f) };
        var setup = CreatureSetup.FromScene(TestScenes.Compose(SceneText([Vector3.Zero], nodes)), EngineScenes.Load).Offscreen!;
        var graph = setup.Graph;
        Assert.Equal(["entity.n000", "entity.n001", "entity.n002"], graph.Nodes.Select(node => node.Id));
        Assert.All(graph.Nodes, node => Assert.Equal((OffscreenNodeKind.Placed, "waypoint"), (node.Kind, node.Tag)));
        Assert.Equal(new[] { (0, 1), (0, 2), (1, 2) }, graph.Pairs.ToArray());
        Assert.Equal(3000, graph.Length(0, 1));
        Assert.Equal(5000, graph.Length(2, 0));
        Assert.Equal(1, graph.Nearest(new Vector3(2.5f, 0f, 1f)));
        Assert.Equal(new Vector3(1.5f, 1f, 0f), graph.Place(0, 1, 1500));
        Assert.Equal((6f, 8f, 10, 1f), (setup.MaterializeRadius, setup.AbstractRadius, setup.Interval, setup.MeetDistance));

        Assert.Null(CreatureSetup.FromScene(TestScenes.Compose(SceneText([Vector3.Zero], nodes, extra: "-entity.rules.")), EngineScenes.Load).Offscreen);
        Assert.Null(CreatureSetup.FromScene(TestScenes.Compose(SceneText([Vector3.Zero], [])), EngineScenes.Load).Offscreen);
        var error = Assert.Throws<FormatException>(() => CreatureSetup.FromScene(TestScenes.Compose(SceneText([Vector3.Zero], nodes, extra: "entity.rules.offscreen.abstract_radius = 5")), EngineScenes.Load));
        Assert.Contains("entity.rules.offscreen", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheShortestWayGoesAlongTheEdges()
    {
        var nodes = new[] { "a", "b", "c", "d", "e" }.Select((id, i) => new OffscreenNode(id, OffscreenNodeKind.Placed, "waypoint", new Vector3(i, 0f, 0f))).ToImmutableArray();
        var graph = new OffscreenGraph(nodes, [(0, 1), (1, 2), (2, 3)]);
        Assert.Equal(3000, graph.Distance(0, 3));
        Assert.Equal(1, graph.NextHop(0, 3));
        Assert.Equal(-1, graph.NextHop(3, 3));
        Assert.Equal(-1, graph.Distance(0, 4));
        Assert.Equal(-1, graph.NextHop(0, 4));
        Assert.Throws<FormatException>(() => { _ = new OffscreenGraph(nodes, [(0, 1), (1, 0)]); });
        Assert.Throws<FormatException>(() => { _ = new OffscreenGraph(nodes, [(2, 2)]); });
    }

    [Fact]
    public void EveryAbstractCreatureMovesOnItsOwnTickOfTheInterval()
    {
        var rules = new Rules();
        using var world = NewWorld(SceneText(Ring(40, 20f), [new(0f, 1f, 0f)]), rules);
        var field = world.Get<CreatureField>()!;
        Run(world, 20);
        Assert.All(Enumerable.Range(0, 40), i => Assert.Equal(CreatureForm.Abstract, field.FormOf(i)));
        rules.Decisions.Clear();
        Run(world, 100);
        // Ten turns each, on the ticks its index says, four creatures a tick.
        Assert.Equal(400, rules.Decisions.Count);
        Assert.All(rules.Decisions, decision => Assert.Equal(0, (decision.Tick + decision.Creature) % 10));
        Assert.All(rules.Decisions.GroupBy(decision => decision.Tick), tick => Assert.Equal(4, tick.Count()));
        Assert.All(rules.Decisions.GroupBy(decision => decision.Creature), creature => Assert.Equal(10, creature.Count()));
    }

    [Fact]
    public void ACreatureOnItsWayAdvancesByItsSpeedAndArrives()
    {
        var rules = new Rules { Speed = 3000 };
        using var world = NewWorld(SceneText([new(-9f, 0f, 0f)], [new(0f, 0f, 0f)]), rules);
        var field = world.Get<CreatureField>()!;
        Run(world, 1);
        // It gave up its body and had its first turn in the same tick: half a meter at 3 m/s.
        var start = field.TravelOf(0);
        Assert.Equal((CreatureForm.Abstract, -1, 0, 500L, 3000), (field.FormOf(0), start.From, start.To, start.Traveled, start.Speed));
        var way = Vector3.Distance(start.Origin, Vector3.Zero);
        Run(world, 60);
        // Six more turns in a second.
        Assert.Equal(3500, field.TravelOf(0).Traveled);
        Assert.Equal(way - 3.5f, Vector3.Distance(field.PositionOf(0), Vector3.Zero), 3);
        Run(world, 200);
        Assert.Equal(new OffscreenTravel(0, Vector3.Zero, -1, 0, 0), field.TravelOf(0));
        Assert.Equal(Vector3.Zero, field.PositionOf(0));
    }

    [Fact]
    public void ABodyIsPutOnTheGroundBelowItsPlaceAndOnlyWhereThereIsGround()
    {
        var rules = new Rules();
        var above = new Vector3(4f, 3f, 5f);
        var below = new Vector3(-20f, -20f, 0f);
        using var world = NewWorld(SceneText([new(4.5f, 0f, 5f), new(-20f, 0f, 1f)], [above, below], amplitude: 0.5f), rules);
        var field = world.Get<CreatureField>()!;
        Run(world, 30);
        Assert.Equal(above, field.PositionOf(0));
        Assert.Equal(below, field.PositionOf(1));

        _focus = new Vector3(4f, 0f, 9f);
        Run(world, 1);
        Assert.True(field.IsEntity(0));
        Assert.Equal([0], rules.Materialized);
        var ground = field.Terrain.HeightAt(above.X, above.Z);
        var center = field.Creatures[0].Center;
        Assert.Equal(above.X, center.X, 2);
        Assert.Equal(above.Z, center.Z, 2);
        Assert.InRange(center.Y - ground, 0f, 0.5f);
        Run(world, 60);
        Assert.True(field.Creatures[0].Supported);
        Assert.InRange(Vector3.Distance(field.Creatures[0].Center, center), 0f, 0.3f);

        // No floor under the other one's place: it waits without a body however near the focus is.
        _focus = below with { Y = 0f };
        Run(world, 30);
        Assert.Equal(CreatureForm.Abstract, field.FormOf(1));
        Assert.Equal(CreatureForm.Abstract, field.FormOf(0));
        Assert.Equal([0], rules.Materialized);
    }

    [Fact]
    public void BetweenTheTwoRadiiACreatureKeepsTheFormItHas()
    {
        var rules = new Rules();
        using var world = NewWorld(SceneText([new(7f, 0f, 0f), new(0f, 0f, 7f)], [new(0f, 0.2f, 7f)]), rules);
        var field = world.Get<CreatureField>()!;
        Run(world, 30);
        Assert.Equal(CreatureForm.Abstract, field.FormOf(0));
        Assert.Equal(CreatureForm.Abstract, field.FormOf(1));
        // 7 m from both: neither gets a body. Nearer than 6 m to the second: it does, and keeps it when the focus is 7 m away again.
        _focus = Vector3.Zero;
        Run(world, 30);
        Assert.Equal(CreatureForm.Abstract, field.FormOf(1));
        _focus = new Vector3(0f, 0f, 2f);
        Run(world, 1);
        Assert.True(field.IsEntity(1));
        _focus = Vector3.Zero;
        Run(world, 30);
        Assert.True(field.IsEntity(1));
        _focus = new Vector3(0f, 0f, -2f);
        Run(world, 1);
        Assert.Equal(CreatureForm.Abstract, field.FormOf(1));
    }

    [Fact]
    public void TwoThatMeetAreHandedToTheGameAndARemovedOneIsGoneForGood()
    {
        var rules = new Rules();
        using var world = NewWorld(SceneText([new(-1f, 0f, 0f), new(1f, 0f, 0f), new(20f, 0f, 0f)], [new(0f, 0.2f, 0f), new(20f, 0.2f, 0f)]), rules);
        var field = world.Get<CreatureField>()!;
        Run(world, 30);
        // The two on the same node meet at every turn of the second; the third is 20 m along the edge.
        Assert.NotEmpty(rules.Meetings);
        Assert.All(rules.Meetings, pair => Assert.Equal((0, 1), pair));
        rules.Outcome = OffscreenOutcome.RemoveSecond;
        rules.Meetings.Clear();
        Run(world, 10);
        Assert.Equal([(0, 1)], rules.Meetings);
        Assert.Equal(CreatureForm.Gone, field.FormOf(1));
        Assert.Equal(CreatureForm.Abstract, field.FormOf(0));
        Run(world, 50);
        Assert.Single(rules.Meetings);
        _focus = Vector3.Zero;
        Run(world, 10);
        Assert.True(field.IsEntity(0));
        Assert.Equal(CreatureForm.Gone, field.FormOf(1));
        using var loaded = Attach(FakeGame.Import(world.ExportState()), rules);
        Assert.Equal(CreatureForm.Gone, loaded.Get<CreatureField>()!.FormOf(1));
        Assert.Equal(world.ExportState(), loaded.ExportState());
    }

    [Fact]
    public void AStateInAnyFormReadsBackAndContinuesTheSame()
    {
        var creatures = Ring(24, 10f);
        var nodes = Ring(7, 12f).Select(node => node with { Y = 0.3f }).ToArray();
        var text = SceneText(creatures, nodes, amplitude: 0.3f);

        List<ulong> Play(World world, int ticks)
        {
            var hashes = new List<ulong>();
            for (var i = 0; i < ticks; i++)
            {
                // The focus goes round, so bodies are given up and taken all the time.
                _focus = new Vector3(11f * MathF.Cos(world.Tick * 0.01f), 0f, 11f * MathF.Sin(world.Tick * 0.01f));
                world.Step(InputFrame.Neutral(FakeGame.Instance.Input));
                hashes.Add(world.ComputeHash());
            }
            return hashes;
        }

        using var world = NewWorld(text, new Rules { Roams = true, Speed = 2000 });
        var expected = Play(world, 900);
        var field = world.Get<CreatureField>()!;
        Assert.Contains(Enumerable.Range(0, 24), field.IsEntity);
        Assert.Contains(Enumerable.Range(0, 24), i => field.FormOf(i) == CreatureForm.Abstract);
        foreach (var split in (int[])[1, 137, 500])
        {
            using var first = NewWorld(text, new Rules { Roams = true, Speed = 2000 });
            Assert.Equal(expected.Take(split), Play(first, split));
            var saved = first.ExportState();
            using var loaded = Attach(FakeGame.Import(saved), new Rules { Roams = true, Speed = 2000 });
            Assert.Equal(saved, loaded.ExportState());
            Assert.Equal(expected.Skip(split), Play(loaded, 900 - split));
        }
    }

    [Theory]
    [InlineData("creature.0.form = abstract", "creature.0.form = ghost")]
    [InlineData("creature.0.travel.to = 0", "creature.0.travel.to = 7")]
    [InlineData("creature.0.travel.from = -1", "creature.0.travel.from = -2")]
    [InlineData("offscreen.edge.0 = 0 1", "offscreen.edge.0 = 1 0")]
    [InlineData("offscreen.interval = 10", "offscreen.interval = 0")]
    [InlineData("field.offscreen = 1", "field.offscreen = 2")]
    [InlineData("offscreen.node_count = 2", "offscreen.node_count = 0")]
    public void AStateThatIsNotAPlaceOnTheGraphIsRefused(string line, string with)
    {
        using var world = NewWorld(SceneText([new(-9f, 0f, 0f)], [new(0f, 0f, 0f), new(5f, 0f, 0f)]), new Rules { Speed = 1000 });
        Run(world, 5);
        var state = world.ExportState();
        Assert.Contains(line + "\n", state, StringComparison.Ordinal);
        Assert.Throws<FormatException>(() => FakeGame.Import(state.Replace(line + "\n", with + "\n", StringComparison.Ordinal)).Dispose());
    }

    [Fact]
    public void WithoutAFocusOrADriverNothingBreaks()
    {
        using var world = EngineScenes.FieldWorld(CreatureSetup.FromScene(TestScenes.Compose(SceneText([new(-9f, 0f, 0f)], [new(0f, 0f, 0f)])), EngineScenes.Load));
        var field = world.Get<CreatureField>()!;
        Run(world, 30);
        Assert.True(field.IsEntity(0));
        field.Focus = _ => Away;
        Run(world, 600);
        // No driver: it walks to the nearest node at the default speed and stays.
        Assert.Equal(new OffscreenTravel(0, Vector3.Zero, -1, 0, 0), field.TravelOf(0));
    }

    /// <summary>Not a limit, a number for docs/引擎MVP架构.md: what a tick costs with 300 creatures in each form.</summary>
    [Fact]
    public void ThreeHundredAbstractCreaturesCostLittle()
    {
        var creatures = Enumerable.Range(0, 300).Select(i => new Vector3(-28f + i % 20 * 3f, 0f, -28f + i / 20 * 3f)).ToArray();
        var nodes = Enumerable.Range(0, 30).Select(i => new Vector3(-25f + i % 6 * 10f, 0.3f, -25f + i / 6 * 10f)).ToArray();
        var text = SceneText(creatures, nodes);

        double Measure(World world, int ticks)
        {
            Run(world, 120);
            var start = Stopwatch.GetTimestamp();
            Run(world, ticks);
            return Stopwatch.GetElapsedTime(start).TotalMicroseconds / ticks;
        }

        using var abstracts = NewWorld(text, new Rules { Roams = true, Speed = 2000, Quiet = true });
        var abstractCost = Measure(abstracts, 3000);
        var field = abstracts.Get<CreatureField>()!;
        Assert.All(Enumerable.Range(0, 300), i => Assert.Equal(CreatureForm.Abstract, field.FormOf(i)));
        using var bodies = EngineScenes.FieldWorld(CreatureSetup.FromScene(TestScenes.Compose(text), EngineScenes.Load));
        var bodyCost = Measure(bodies, 300);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"300 creatures, microseconds per tick: abstract {abstractCost:F1}, with bodies {bodyCost:F1}"));
        Assert.True(abstractCost < bodyCost);
    }
}
