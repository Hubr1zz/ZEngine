using System.Numerics;
using ZEngine.Core;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Tests;

/// <summary>World streaming: the determinism contract (docs/引擎MVP架构.md 2.2), the derived cells and the shared resources.</summary>
public sealed class StreamingTests
{
    private const int Ticks = 900;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // East through both doors, then back.
    private static InputFrame Script(long tick) => WalkGame.Instance.Move(tick < 600 ? 1 : -1);

    private static (string State, List<ulong> Hashes) Walk(World world, long until = Ticks)
    {
        var hashes = new List<ulong>();
        while (world.Tick < until)
        {
            world.Step(Script(world.Tick));
            hashes.Add(world.ComputeHash());
        }
        return (world.ExportState(), hashes);
    }

    [Fact]
    public void ALoaderTenTimesSlowerChangesNoTickOfTheWalk()
    {
        using var fast = OpenWorld.Rooms();
        using var slow = OpenWorld.Rooms(slowdown: 10);
        using var first = fast.NewWorld();
        using var second = slow.NewWorld();
        var expected = Walk(first);
        var actual = Walk(second);
        Assert.Equal(expected.Hashes, actual.Hashes);
        Assert.Equal(expected.State, actual.State);
        Assert.True(slow.Cells.Waits > 0, "the slow loader was never late, so this test shows nothing");
        // It did go through both doors, up to the wall or a rack, and came back.
        using var east = fast.NewWorld();
        Walk(east, 600);
        Assert.InRange(WalkGame.Instance.Player(east)!.Value.X, 44f, 52f);
        Assert.InRange(WalkGame.Instance.Player(first)!.Value.X, 16f, 30f);
    }

    [Fact]
    public void AReplayOfTheWalkReachesTheRecordedHashWithASlowLoader()
    {
        var game = WalkGame.Instance;
        var scene = new ReplayScene(OpenWorld.ThreeRooms, 7);
        using var recording = OpenWorld.Rooms();
        using var world = recording.NewWorld();
        var recorder = new ReplayRecorder(world.TickRate);
        while (world.Tick < 500)
            recorder.Step(world, Script(world.Tick));
        var clip = recorder.Export(world, game).InScene(scene);
        var whole = Replay.FromSeed(game, 1, world.TickRate, Enumerable.Range(0, 500).Select(tick => Script(tick)), world.ComputeHash()).InScene(scene);
        Assert.Contains("replay.start = inline\n", clip.ToText());
        Assert.Contains("replay.start = scene\n", whole.ToText());
        using var slow = OpenWorld.Rooms(slowdown: 10);
        foreach (var replay in (Replay[])[clip, whole])
        {
            var parsed = Replay.Parse(game, replay.ToText());
            Assert.Equal(replay.ToText(), parsed.ToText());
            Assert.Equal(scene, parsed.Scene);
            using var again = slow.Bind(parsed.CreateStartWorld(game));
            foreach (var input in parsed.Inputs)
                again.Step(input);
            Assert.Equal(replay.EndHash, again.ComputeHash());
            Assert.Equal(world.ExportState(), again.ExportState());
        }
    }

    /// <summary>A scene file streams when it was run as a world of one region; the replay says which, since its name does not.</summary>
    [Fact]
    public void AReplayInASingleSceneSaysWhetherItStartsInItsWorld()
    {
        var game = WalkGame.Instance;
        var scene = new ReplayScene("testbed/assets/thin_walls.scene", 7);
        using var world = game.CreateWorld(1, FixedTimestep.DefaultTickRate);
        var replay = Replay.FromSeed(game, 1, world.TickRate, Enumerable.Range(0, 20).Select(tick => Script(tick)), world.ComputeHash());
        var whole = replay.InScene(scene);
        var streamed = replay.InScene(scene, isStreamed: true);
        Assert.False(whole.StartsInScene);
        Assert.True(streamed.StartsInScene);
        Assert.Contains("replay.start = seed\n", whole.ToText());
        Assert.Contains("replay.start = scene\n", streamed.ToText());
        foreach (var written in (Replay[])[whole, streamed])
        {
            var parsed = Replay.Parse(game, written.ToText());
            Assert.Equal(written.ToText(), parsed.ToText());
            Assert.Equal(written.StartsInScene, parsed.StartsInScene);
            Assert.Equal(scene, parsed.Scene);
        }
        // A world always streams, and a start in a scene needs one.
        Assert.Throws<ArgumentException>(() => replay.InScene(new ReplayScene(OpenWorld.ThreeRooms, 7), isStreamed: false));
        var inWorld = replay.InScene(new ReplayScene(OpenWorld.ThreeRooms, 7)).ToText();
        Assert.Throws<FormatException>(() => Replay.Parse(game, inWorld.Replace("replay.start = scene", "replay.start = seed", StringComparison.Ordinal)));
        Assert.Throws<FormatException>(() => Replay.Parse(game, replay.ToText().Replace("replay.start = seed", "replay.start = scene", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheWalkCanBeExportedAtAnyTickAndContinued()
    {
        using var rooms = OpenWorld.Rooms();
        using var whole = rooms.NewWorld();
        var expected = Walk(whole, 420).State;
        for (var split = 0; split < 420; split += 37)
        {
            using var first = rooms.NewWorld();
            var state = Walk(first, split).State;
            using var second = rooms.Bind(WalkGame.Instance.ImportState(state));
            Assert.Equal(state, second.ExportState());
            Assert.Equal(expected, Walk(second, 420).State);
        }
    }

    [Fact]
    public void ACellBecomesActiveExactlyKTicksAfterItsRequestAndIsNotReadBefore()
    {
        var source = new FakeCells(new WorldStreamSettings(16f, 2f, 30f, 8f, 60));
        using var world = NewFakeWorld(source);
        var stream = world.Get<WorldStream>()!;
        // Request radius 2 + 30 x 60 / 60 = 32 m: from x 8 the cell at 32..48 is asked for at once, the one at 48 is not.
        var waiting = new CellId(2, 0, 0);
        var requested = stream.Cells[waiting];
        Assert.Equal(new CellState(CellPhase.Requested, 0), requested);
        Assert.False(stream.Cells.ContainsKey(new CellId(3, 0, 0)));
        while (world.Tick < 60)
        {
            Assert.Equal(requested, stream.Cells[waiting]);
            Assert.DoesNotContain(waiting, source.Waited);
            Assert.False(stream.Raycast(new Vector3(33f, 8f, 8f), Vector3.UnitX, out _));
            Run(world, 1);
        }
        Assert.Equal(requested, stream.Cells[waiting]);
        Run(world, 1);
        Assert.Equal(new CellState(CellPhase.Active, 60), stream.Cells[waiting]);
        Assert.Contains(waiting, source.Waited);
        Assert.True(stream.Raycast(new Vector3(33f, 8f, 8f), Vector3.UnitX, out _));
    }

    [Fact]
    public void CellsAreReleasedWithHysteresisAndForgottenAfterTheSameDelay()
    {
        var source = new FakeCells(new WorldStreamSettings(16f, 2f, 30f, 8f, 60));
        using var world = NewFakeWorld(source);
        var walker = world.Get<Walker>()!;
        var stream = world.Get<WorldStream>()!;
        var cell = new CellId(0, 0, 0);
        Assert.Equal(CellPhase.Active, stream.Cells[cell].Phase);
        // Requested up to 32 m, kept up to 40 m.
        walker.Position = new Vector3(16f + 39f, 8f, 8f);
        Run(world, 1);
        Assert.Equal(CellPhase.Active, stream.Cells[cell].Phase);
        walker.Position = new Vector3(16f + 41f, 8f, 8f);
        Run(world, 1);
        Assert.Equal(CellPhase.Released, stream.Cells[cell].Phase);
        Assert.False(stream.Raycast(new Vector3(1f, 8f, 8f), Vector3.UnitX, out _));
        Run(world, 59);
        Assert.Contains(cell, source.Held);
        Run(world, 1);
        Assert.False(stream.Cells.ContainsKey(cell));
        Assert.DoesNotContain(cell, source.Held);
    }

    [Fact]
    public void ATeleportActivatesTheCellsAroundAtOnce()
    {
        var source = new FakeCells(WorldStreamSettings.Default);
        using var world = NewFakeWorld(source);
        var there = new Vector3(500f, 8f, 8f);
        world.Get<Walker>()!.Position = there;
        Run(world, 1);
        var stream = world.Get<WorldStream>()!;
        Assert.Equal(CellPhase.Active, stream.Cells[CellId.Of(there, 16f)].Phase);
        Assert.All(stream.Cells.Where(cell => cell.Key.X < 10), cell => Assert.Equal(CellPhase.Released, cell.Value.Phase));
    }

    [Fact]
    public void AWorldKeptWholeHasEveryCellActiveFromTheStartAndGivesNoneBack()
    {
        var far = new CellId(40, 0, 0);
        var source = new FakeCells(WorldStreamSettings.Resident()) { Known = [new CellId(0, 0, 0), far] };
        using var world = NewFakeWorld(source);
        var stream = world.Get<WorldStream>()!;
        Assert.Equal(2, stream.Cells.Count);
        Assert.Equal(new CellState(CellPhase.Active, 0), stream.Cells[far]);
        Assert.Contains(far, source.Waited);
        var state = world.ComputeHash();
        world.Get<Walker>()!.Position = new Vector3(5000f, 8f, 8f);
        Run(world, 200);
        Assert.Equal(2, stream.Cells.Count);
        Assert.All(stream.Cells.Values, cell => Assert.Equal(new CellState(CellPhase.Active, 0), cell));
        Assert.Equal(2, source.Held.Count);
        Assert.NotEqual(state, world.ComputeHash());
    }

    [Fact]
    public void AWorldKeptWholeReadFromAStateIsBoundWithTheSameCells()
    {
        var source = new FakeCells(WorldStreamSettings.Resident()) { Known = [new CellId(0, 0, 0), new CellId(40, 0, 0)] };
        string text;
        ulong hash;
        using (var world = NewFakeWorld(source))
        {
            Run(world, 5);
            text = world.ExportState();
            hash = world.ComputeHash();
        }
        Assert.Empty(source.Held);
        using var again = WalkGame.Instance.ImportState(text);
        again.Get<WorldStream>()!.Bind(again, source, WalkGame.Instance.Player);
        Assert.Equal(2, source.Held.Count);
        Assert.Equal(hash, again.ComputeHash());
    }

    [Fact]
    public void TheGroundAnswersWhereNoCellDoesAndIsNoState()
    {
        using var world = NewFakeWorld(new FakeCells(WorldStreamSettings.Default));
        var stream = world.Get<WorldStream>()!;
        var hash = world.ComputeHash();
        var version = stream.ActiveVersion;
        // Above every cell of the fake world, whose cells lie in a row at height 0 to 16.
        var above = new Vector3(8f, 100f, 8f);
        var down = new Vector3(0f, -10f, 0f);
        Assert.False(stream.Raycast(above, down, out _));
        Assert.False(stream.SphereContact(above, 1f, out _, out _));

        stream.SetGround(new Floor());
        Assert.NotEqual(version, stream.ActiveVersion);
        Assert.Equal(hash, world.ComputeHash());
        Assert.True(stream.Raycast(above, down, out var hit));
        Assert.Equal(Floor.Hit, hit);
        Assert.True(stream.SphereContact(above, 1f, out var normal, out var depth));
        Assert.Equal((Vector3.UnitY, 0.5f), (normal, depth));
        // Inside an active cell, whose solid stops every ray where it starts: the nearer hit wins.
        Assert.True(stream.Raycast(new Vector3(8f, 8f, 8f), down, out hit));
        Assert.Equal(0f, hit.Fraction);

        stream.SetGround(null);
        Assert.False(stream.Raycast(above, down, out _));
    }

    [Fact]
    public void EveryThreadGetsItsOwnQueryOfTheGround()
    {
        using var world = NewFakeWorld(new FakeCells(WorldStreamSettings.Resident()));
        var stream = world.Get<WorldStream>()!;
        var floor = new Floor();
        stream.SetGround(floor);
        var threads = stream.Threads(3)!;
        Assert.Equal(2, floor.Queries);
        Assert.Same(stream, threads[0]);
        for (var thread = 0; thread < 3; thread++)
        {
            Assert.True(threads[thread].Raycast(Vector3.Zero, -Vector3.UnitY, out var hit));
            Assert.Equal(Floor.Hit, hit);
        }
        // Asked again, nothing new is made.
        stream.Threads(3);
        Assert.Equal(2, floor.Queries);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(1e30f)]
    public void APlayerThatFlewOffChangesNoCell(float x)
    {
        var source = new FakeCells(WorldStreamSettings.Default);
        using var world = NewFakeWorld(source);
        var held = source.Held.ToArray();
        world.Get<Walker>()!.Position = new Vector3(x, 8f, 8f);
        Run(world, 100);
        Assert.Equal(held, source.Held);
        Assert.Contains(world.Get<WorldStream>()!.Cells.Values, cell => cell.Phase == CellPhase.Active);
    }

    [Fact]
    public void ASolidOfImpossibleSizeIsAnErrorWithItsName()
    {
        using var folder = new WorldFolder();
        folder.Replace("hall.scene", "entity.hall_crate_1.collider.size = 1.2 1.2 1.2", "entity.hall_crate_1.collider.size = 1.2 1200000 1.2");
        Assert.Contains("entity.hall_crate_1", Assert.Throws<FormatException>(folder.Open).Message);
    }

    [Fact]
    public void ADamagedCacheFileIsDerivedAgain()
    {
        using var folder = new WorldFolder();
        folder.Open().Dispose();
        var region = Directory.EnumerateFiles(Directory.GetDirectories(folder.PathOf("cache")).Single(), "hall-*.region").Single();
        var bytes = File.ReadAllBytes(region);
        File.WriteAllBytes(region, bytes[..^100]);
        using var again = folder.Open();
        Assert.Contains("1 region(s) derived", again.Log.ToString());
        Assert.Equal(bytes, File.ReadAllBytes(region));
    }

    [Fact]
    public void WorldsGiveEveryCellBack()
    {
        using var rooms = OpenWorld.Rooms();
        using (var first = rooms.NewWorld())
        using (var second = rooms.NewWorld())
        {
            Walk(first, 300);
            Walk(second, 40);
            Assert.True(rooms.Cells.Count > 0);
        }
        Assert.Equal(0, rooms.Cells.Count);
    }

    [Fact]
    public void AStateNeedsItsWorldBeforeItRunsAndItsCellsAreChecked()
    {
        using var world = WalkGame.Instance.CreateWorld(1, FixedTimestep.DefaultTickRate);
        world.AddModule(new WorldStream(OpenWorld.ThreeRooms));
        Assert.Throws<InvalidOperationException>(() => Run(world, 1));
        using var fresh = WalkGame.Instance.CreateWorld(1, FixedTimestep.DefaultTickRate);
        fresh.AddModule(new WorldStream(OpenWorld.ThreeRooms));
        var text = fresh.ExportState().Replace("stream.world =", "stream.cell.1_2_3 = asleep 4\nstream.world =", StringComparison.Ordinal);
        Assert.Contains("requested|active|released", Assert.Throws<FormatException>(() => WalkGame.Instance.ImportState(text)).Message);
    }

    [Fact]
    public void AWallAcrossACellBoundaryIsSolidOnBothSidesOfIt()
    {
        using var rooms = OpenWorld.Rooms();
        using var world = rooms.NewWorld();
        Walk(world, 200);
        var stream = world.Get<WorldStream>()!;
        // The south wall of the corridor runs from x 8 to 32 with its face at z 2.7; cells end at x 16.
        for (var x = 8.5f; x < 24f; x += 0.5f)
        {
            Assert.True(stream.Raycast(new Vector3(x, 1.5f, 0f), new Vector3(0f, 0f, 5f), out var hit), $"x {x}");
            Assert.Equal(2.7f, hit.Fraction * 5f, 1e-3f);
        }
    }

    [Fact]
    public void EveryEntityIsInThePartOfItsCell()
    {
        using var rooms = OpenWorld.Rooms();
        var content = rooms.Content;
        Assert.Equal(content.Scene.Entities.Count, content.Parts.Sum(part => part.Entities));
        Assert.Equal(6, content.Parts.Sum(part => part.Lights));
        foreach (var part in content.Parts)
        {
            var data = content.LoadPart(part);
            Assert.Equal(part.Instances, data.Instances.Length);
            Assert.Equal(part.ColliderTriangles * 3, data.ColliderIndices.Length);
            Assert.All(data.Entities, id => Assert.Equal(part.Cell, CellId.Of(content.Scene.Find(id)!.Position, content.File.Stream.Cell)));
        }
    }

    [Fact]
    public void TheCacheIsReusedUntilARegionChanges()
    {
        using var folder = new WorldFolder();
        using (var first = folder.Open())
            Assert.Contains("3 region(s) derived", first.Log.ToString());
        using (var second = folder.Open())
            Assert.Contains("0 region(s) derived", second.Log.ToString());
        folder.Replace("store.scene", "entity.store_rack_1.box.size = 2 3 2", "entity.store_rack_1.box.size = 2 4 2");
        using var third = folder.Open();
        Assert.Contains("1 region(s) derived", third.Log.ToString());
    }

    [Fact]
    public void TheFingerprintFollowsTheSolidsNotTheLamps()
    {
        using var folder = new WorldFolder();
        var original = folder.Fingerprint();
        Assert.Equal(original, folder.Fingerprint());
        folder.Replace("hall.scene", "entity.hall_lamp.light.intensity = 40", "entity.hall_lamp.light.intensity = 80");
        Assert.Equal(original, folder.Fingerprint());
        folder.Replace("hall.scene", "entity.hall_crate_1.collider.size = 1.2 1.2 1.2", "entity.hall_crate_1.collider.size = 1.2 1.2 1.3");
        var resized = folder.Fingerprint();
        Assert.NotEqual(original, resized);
        folder.Replace("three_rooms.world", "stream.activation_ticks = 60", "stream.activation_ticks = 61");
        Assert.NotEqual(resized, folder.Fingerprint());
    }

    [Fact]
    public async Task LoadJobsOfTheSimulationGoFirstAndErrorsComeOutOfTheTask()
    {
        using var queue = new LoadQueue(threads: 1);
        using var gate = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var order = new List<string>();
        var blocker = queue.Run(() =>
        {
            started.Set();
            return gate.Wait(Patience);
        });
        Assert.True(started.Wait(Patience));
        var picture = queue.Run(() => Add(order, "picture"));
        var simulation = queue.Run(() => Add(order, "simulation"), forSimulation: true);
        var broken = queue.Run<int>(() => throw new IOException("gone"));
        Assert.Equal(4, queue.Pending);
        gate.Set();
        await Task.WhenAll(blocker, picture, simulation).WaitAsync(Patience);
        Assert.Equal(["simulation", "picture"], order);
        await Assert.ThrowsAsync<IOException>(() => broken);
    }

    [Fact]
    public async Task WhoeverAwaitsALoadJobDoesNotGoOnOnTheLoadingThread()
    {
        using var queue = new LoadQueue(threads: 1);
        using var gate = new ManualResetEventSlim();
        var job = queue.Run(() => gate.Wait(Patience));
        var waiting = Task.Run(async () =>
        {
            await job.ConfigureAwait(false);
            return Thread.CurrentThread.Name;
        });
        // The job ends only after somebody waits for it.
        await Task.Delay(100);
        gate.Set();
        Assert.DoesNotContain("load", await waiting.WaitAsync(Patience) ?? "");
        // Disposed from here, after a real wait: on a loading thread the queue would wait for itself forever.
    }

    [Fact]
    public void ResourceHandlesCountLingerAndGoStale()
    {
        var freed = new List<string>();
        var table = new ResourceTable<string, string>(freed.Add, 10);
        var first = table.Acquire("wall", out var created);
        Assert.True(created);
        var second = table.Acquire("wall", out created);
        Assert.False(created);
        Assert.Equal(first, second);
        Assert.Null(table.Get(first));
        Assert.True(table.TrySet(first, "wall mesh", 100));
        table.Release(first, 5);
        Assert.Equal(0, table.Collect(100));
        table.Release(second, 100);
        Assert.Throws<InvalidOperationException>(() => table.Release(second, 100));
        Assert.Equal(0, table.Collect(109));
        // Taken again in time: not loaded twice.
        table.Acquire("wall", out created);
        Assert.False(created);
        Assert.Equal(0, table.Collect(200));
        table.Release(first, 200);
        Assert.Equal(1, table.Collect(210));
        Assert.Equal(["wall mesh"], freed);
        Assert.Equal((0, 0, 0L), (table.Count, table.References, table.Bytes));
        var reused = table.Acquire("door", out _);
        Assert.Equal(first.Index, reused.Index);
        Assert.False(table.IsLive(first));
        Assert.False(table.TrySet(first, "late", 1));
        Assert.Throws<InvalidOperationException>(() => table.Get(first));
    }

    private static int Add(List<string> order, string name)
    {
        order.Add(name);
        return order.Count;
    }

    private static void Run(World world, int ticks)
    {
        for (var i = 0; i < ticks; i++)
            world.Step(WalkGame.Instance.Move(0));
    }

    private static World NewFakeWorld(FakeCells source)
    {
        var world = WalkGame.Instance.CreateWorld(1, FixedTimestep.DefaultTickRate);
        world.Get<Walker>()!.Position = new Vector3(8f, 8f, 8f);
        var stream = new WorldStream("fake.world");
        world.AddModule(stream);
        stream.Bind(world, source, WalkGame.Instance.Player);
        return world;
    }

    /// <summary>One row of cells along x; every one answers each ray and no contact.</summary>
    private sealed class FakeCells(WorldStreamSettings settings) : ICellSource
    {
        public WorldStreamSettings Settings => settings;

        public HashSet<CellId> Held { get; } = [];

        public HashSet<CellId> Waited { get; } = [];

        public bool Contains(CellId cell) => cell is { Y: 0, Z: 0 };

        /// <summary>What a world kept whole holds.</summary>
        public CellId[] Known { get; init; } = [];

        public IEnumerable<CellId> All => Known;

        public void Request(CellId cell) => Assert.True(Held.Add(cell));

        public ISurfaceQuery Wait(CellId cell, long? tick)
        {
            Assert.Contains(cell, Held);
            Waited.Add(cell);
            return new Solid();
        }

        public void Release(CellId cell) => Assert.True(Held.Remove(cell));
    }

    /// <summary>Solids of no cell: answers every ray and every sphere the same, from any thread.</summary>
    private sealed class Floor : ISurfaceQuery, IThreadedSurface
    {
        public static readonly SurfaceHit Hit = new(new Vector3(1f, 2f, 3f), Vector3.UnitY, 0.25f);

        public int Queries { get; private set; }

        public ISurfaceQuery CreateQuery()
        {
            Queries++;
            return new Floor();
        }

        public bool Raycast(Vector3 origin, Vector3 delta, out SurfaceHit hit)
        {
            hit = Hit;
            return true;
        }

        public bool SphereContact(Vector3 center, float radius, out Vector3 normal, out float depth)
        {
            normal = Vector3.UnitY;
            depth = 0.5f;
            return true;
        }
    }

    private sealed class Solid : ISurfaceQuery
    {
        public bool Raycast(Vector3 origin, Vector3 delta, out SurfaceHit hit)
        {
            hit = default;
            return true;
        }

        public bool SphereContact(Vector3 center, float radius, out Vector3 normal, out float depth)
        {
            normal = default;
            depth = 0f;
            return false;
        }
    }
}
