using System.Diagnostics;
using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>Creatures on the solids of a streamed world: the body step runs on several threads and gives the state of one.</summary>
public sealed class StreamedCreatureTests(ITestOutputHelper output)
{
    private const int Side = 12;
    private const int Ticks = 300;
    private const int Warmup = 60;

    private static readonly Vector3 _focus = new(-4f, 0f, 1f);

    [Fact]
    public void ManyCreaturesStepTheSameOnAnyThreadCount()
    {
        using var rooms = OpenWorld.Rooms();
        var single = Run(rooms, 1);
        var threaded = Run(rooms, 8);
        output.WriteLine($"{Side * Side} creatures over {single.Cells} active cells, {Ticks} ticks: {single.Microseconds:F0} us/tick on 1 thread, {threaded.Microseconds:F0} us/tick on 8");
        Assert.True(single.Moved > 0.5f, $"the creatures moved {single.Moved} m, so this test shows nothing");
        Assert.Equal(single.Hashes, threaded.Hashes);
        Assert.Equal(single.State, threaded.State);
    }

    [Fact]
    public void QueriesFindWhatAScanOfEveryActiveCellFinds()
    {
        var settings = new WorldStreamSettings(4f, 14f, 1f, 2f, 60);
        var layout = new InputLayout([]);
        using var world = new World(1, FixedTimestep.DefaultTickRate, layout);
        var stream = new WorldStream("grid.world");
        world.AddModule(stream);
        stream.Bind(world, new GridCells(settings), _ => new Vector3(2f, 2f, 2f));
        var active = stream.Cells.Where(cell => cell.Value.Phase == CellPhase.Active).Select(cell => (Cell: cell.Key, Solid: new GridSolid(cell.Key))).ToArray();
        Assert.True(active.Length > 100, $"{active.Length} active cells");
        var random = new Random(7);
        var queries = new (Vector3 Origin, Vector3 Delta)[4000];
        for (var i = 0; i < queries.Length; i++)
        {
            // Halves of a meter: many of the boxes end exactly on a face between cells. Every tenth ray is a long one.
            var reach = i % 10 == 0 ? 80 : 12;
            queries[i] = (new Vector3(random.Next(-40, 41), random.Next(-40, 41), random.Next(-40, 41)) * 0.5f, new Vector3(random.Next(-reach, reach + 1), random.Next(-reach, reach + 1), random.Next(-reach, reach + 1)) * 0.5f);
        }
        var hits = 0;
        foreach (var (origin, delta) in queries)
        {
            var expected = false;
            var expectedHit = default(SurfaceHit);
            var min = Vector3.Min(origin, origin + delta);
            var max = Vector3.Max(origin, origin + delta);
            foreach (var (cell, solid) in active)
            {
                if (!Touches(cell, settings.Cell, min, max) || !solid.Raycast(origin, delta, out var candidate) || (expected && candidate.Fraction >= expectedHit.Fraction))
                    continue;
                expectedHit = candidate;
                expected = true;
            }
            Assert.Equal(expected, stream.Raycast(origin, delta, out var hit));
            Assert.Equal(expectedHit, hit);
            if (expected)
                hits++;

            var radius = MathF.Abs(delta.X);
            var expectedDepth = 0f;
            var expectedNormal = Vector3.Zero;
            foreach (var (cell, solid) in active)
            {
                if (!Touches(cell, settings.Cell, origin - new Vector3(radius), origin + new Vector3(radius)) || !solid.SphereContact(origin, radius, out var normal, out var depth) || depth <= expectedDepth)
                    continue;
                expectedNormal = normal;
                expectedDepth = depth;
            }
            Assert.Equal(expectedDepth > 0f, stream.SphereContact(origin, radius, out var foundNormal, out var foundDepth));
            Assert.Equal((expectedNormal, expectedDepth), (foundNormal, foundDepth));
        }
        Assert.True(hits > 1000, $"{hits} rays hit");

        var started = Stopwatch.GetTimestamp();
        for (var round = 0; round < 50; round++)
        {
            foreach (var (origin, delta) in queries)
                stream.Raycast(origin, delta, out _);
        }
        output.WriteLine($"{active.Length} active cells: {Stopwatch.GetElapsedTime(started).TotalNanoseconds / (50 * queries.Length):F0} ns per ray");
    }

    private static bool Touches(CellId cell, float size, Vector3 min, Vector3 max)
    {
        var low = cell.Min(size);
        var high = cell.Max(size);
        return low.X <= max.X && low.Y <= max.Y && low.Z <= max.Z && high.X >= min.X && high.Y >= min.Y && high.Z >= min.Z;
    }

    /// <summary>Solids everywhere.</summary>
    private sealed class GridCells(WorldStreamSettings settings) : ICellSource
    {
        public WorldStreamSettings Settings => settings;

        public bool Contains(CellId cell) => true;

        public void Request(CellId cell)
        {
        }

        public ISurfaceQuery Wait(CellId cell, long? tick) => new GridSolid(cell);

        public void Release(CellId cell)
        {
        }
    }

    /// <summary>Answers every query with numbers that tell which cell it was; many cells give the same fraction and depth, so ties are common.</summary>
    private sealed class GridSolid(CellId cell) : ISurfaceQuery
    {
        private readonly int _key = ((cell.X * 31 + cell.Y) * 31 + cell.Z) & 0xFFFF;

        public bool Raycast(Vector3 origin, Vector3 delta, out SurfaceHit hit)
        {
            hit = new SurfaceHit(new Vector3(cell.X, cell.Y, cell.Z), Vector3.UnitY, _key % 5 / 8f);
            return _key % 7 != 0;
        }

        public bool SphereContact(Vector3 center, float radius, out Vector3 normal, out float depth)
        {
            normal = new Vector3(cell.X, cell.Y, cell.Z);
            depth = _key % 4 / 4f;
            return depth > 0f;
        }
    }

    private static (string State, List<ulong> Hashes, double Microseconds, int Cells, float Moved) Run(OpenWorld rooms, int parallelism)
    {
        var spawns = new List<CreatureSpawn>();
        for (var i = 0; i < Side * Side; i++)
            spawns.Add(new CreatureSpawn(0, new Vector2(_focus.X - 2f + i % Side * 0.35f, _focus.Z - 2f + i / Side * 0.35f), i * 0.7f, _focus.Y));
        var field = CreatureField.Create(new CreatureSetup(null, [EngineScenes.Lizard], [.. spawns], null));
        field.Parallelism = parallelism;
        field.Driver = new Circler(field.Creatures.Length);
        var layout = new InputLayout([]);
        using var world = new World(1, FixedTimestep.DefaultTickRate, layout);
        world.AddModule(field);
        var stream = new WorldStream(OpenWorld.ThreeRooms);
        world.AddModule(stream);
        stream.Bind(world, rooms.Cells, _ => _focus);
        var start = field.Creatures[0].Center;
        var hashes = new List<ulong>();
        var spent = 0L;
        for (var tick = 0; tick < Ticks; tick++)
        {
            var started = Stopwatch.GetTimestamp();
            world.Step(InputFrame.Neutral(layout));
            if (tick >= Warmup)
                spent += Stopwatch.GetTimestamp() - started;
            hashes.Add(world.ComputeHash());
        }
        var cells = stream.Cells.Count(cell => cell.Value.Phase == CellPhase.Active);
        return (world.ExportState(), hashes, spent * 1e6 / Stopwatch.Frequency / (Ticks - Warmup), cells, Vector3.Distance(start, field.Creatures[0].Center));
    }

    /// <summary>Every creature walks a circle of its own.</summary>
    private sealed class Circler(int count) : ICreatureDriver
    {
        private readonly Vector3[] _wishes = new Vector3[count];

        public void Think(CreatureField field, World world, InputFrame input)
        {
            for (var i = 0; i < _wishes.Length; i++)
            {
                var angle = i * 0.7f + world.Tick * 0.01f;
                _wishes[i] = new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle));
            }
        }

        public Vector3 Act(Handle creature, ISurfaceQuery query) => _wishes[creature.Index];
    }
}
