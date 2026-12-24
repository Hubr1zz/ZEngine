using System.Globalization;
using System.Numerics;
using System.Text;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Streaming;

namespace ZEngine.Tests;

/// <summary>Writes <c>.dressing</c> files for small worlds, with the atlases of the testbed unless a test brings its own.</summary>
internal static class DressingText
{
    private static readonly string _atlases = Path.Combine(TestRepo.Root, "testbed", "assets", "dressing");

    public static readonly string Tiles = Path.Combine(_atlases, "atlas.tiles");
    public static readonly string FoliageAtlas = Path.Combine(_atlases, "foliage_atlas.png");
    public static readonly string DecalAtlas = Path.Combine(_atlases, "decal_atlas.png");

    public static string Head(string? tiles = null, string? foliage = null, string? decal = null) => $"""
        dressing.decal_atlas = {decal ?? DecalAtlas}
        dressing.foliage_atlas = {foliage ?? FoliageAtlas}
        dressing.tiles = {tiles ?? Tiles}
        material.leaf.alpha_cutoff = 0.45
        material.leaf.avg_color = C4C4C4
        material.leaf.row = leaf
        material.leaf.row2 = root
        material.leaf.row2_weight = 1
        material.leaf.wind = 1
        material.leaf.wrap = 0.5

        """;

    public static string Cross(string name, Vector3 p) => FormattableString.Invariant($"foliage.{name} = cross leaf fern_a {p.X} {p.Y} {p.Z} 0 1 0 0 0 1 0.8 0.8 0.1 1\n");

    public static string Hang(string name, Vector3 p) => FormattableString.Invariant($"foliage.{name} = hang leaf vine_a {p.X} {p.Y} {p.Z} 0 -1 0 0 0 1 0.4 1.2 0.05 1\n");

    public static string Flat(string name, Vector3 p) => FormattableString.Invariant($"foliage.{name} = flat leaf ivy_wall_a {p.X} {p.Y} {p.Z} 0 0 1 0 1 0 0.8 0.8 0 1\n");

    public static string Puddle(string name, Vector3 p) => FormattableString.Invariant($"decal.{name} = puddle_a {p.X} {p.Y} {p.Z} 0 1 0 0 0 1 1.4 1.1 0.4 0.4 0 0 0.45 0.2 0 0 0\n");

    /// <summary>A sun: a streamed world gets no light of its own.</summary>
    public const string Sun = """
        entity.sun.transform.position = 0 0 0
        entity.sun.transform.rotation = -33.6054 -154.9831 0
        entity.sun.transform.scale = 1 1 1
        entity.sun.light.bounce_row = none
        entity.sun.light.color = 1 0.95 0.85
        entity.sun.light.inner_cone = 0
        entity.sun.light.intensity = 3
        entity.sun.light.outer_cone = 45
        entity.sun.light.range = 0
        entity.sun.light.scatter_distance = 0
        entity.sun.light.scatter_intensity = 0
        entity.sun.light.scatter_radius = 8
        entity.sun.light.tint = 0
        entity.sun.light.type = directional
        entity.sun.light.vol_intensity = 1
        entity.sun.light.vol_range = 0

        """;

    /// <summary>The entity that names the dressing of a region.</summary>
    public static string Entity(string name, string path) => $"""
        entity.{name}.dressing.source = {path.Replace('\\', '/')}
        entity.{name}.transform.position = 0 0 0
        entity.{name}.transform.rotation = 0 0 0
        entity.{name}.transform.scale = 1 1 1

        """;
}

/// <summary>Dressing of a streamed world (docs/S5GPU驱动.md 第 10 节) without a device: cells, cache, gates and room.</summary>
public sealed class WorldDressingTests : IDisposable
{
    private readonly RainWorldFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private string Write(string file, string text)
    {
        File.WriteAllText(_folder.PathOf(file), text);
        return _folder.PathOf(file);
    }

    private static string Yard(string name, float size, string dressing, float x = 0f) => RainWorldFolder.Region(name, new Vector3(x, 5f, 0f), new Vector3(size, 20f, size)) + DressingText.Entity(name + "_dressing", dressing);

    private static string DerivedBy(Action<StringWriter> open)
    {
        using var log = new StringWriter(CultureInfo.InvariantCulture);
        open(log);
        return log.ToString();
    }

    [Fact]
    public void EveryCellHoldsItsCardsAndDecalsAlsoFromTheCache()
    {
        var a = new Vector3(2f, 0f, 2f);
        var b = new Vector3(20f, 0f, 2f);
        var path = Write("yard.dressing", DressingText.Head() + DressingText.Cross("fern.0001", a) + DressingText.Cross("fern.0002", b) + DressingText.Hang("vine.0001", b) + DressingText.Flat("ivy.0001", a) + DressingText.Puddle("puddle.0001", b) + "moisture.foliage.fern = 0.2 0.8\n");
        var whole = DressingFile.Read(File.ReadAllText(path), path);
        var first = _folder.Open(null, new StringWriter(), ("yard", Yard("yard", 60f, path)));
        WorldContent? cached = null;
        Assert.Contains("0 region(s) derived", DerivedBy(log => cached = _folder.Open(null, log, ("yard", Yard("yard", 60f, path)))), StringComparison.Ordinal);
        foreach (var world in (WorldContent[])[first, cached!])
        {
            var near = world.Parts.Single(part => part.Cell == CellId.Of(a, 16f));
            var far = world.Parts.Single(part => part.Cell == CellId.Of(b, 16f));
            Assert.Equal(new DressingCounts(1, 3, 0, 0), near.Dressing);
            Assert.Equal(new DressingCounts(0, 3, 1, 1), far.Dressing);
            Assert.True(near.IsDrawn && far.IsDrawn);
            Assert.Null(world.LoadPart(near).Dressing);
            var data = new[] { world.LoadPart(near, true).Dressing!, world.LoadPart(far, true).Dressing! };
            Assert.Equal(whole.Cards.OrderBy(Key), data.SelectMany(part => part.Cards).OrderBy(Key));
            Assert.Equal(whole.Decals, data.SelectMany(part => part.Decals));
            // The gate still covers the three cards of its entry, which have its anchor.
            foreach (var part in data)
            {
                var gate = Assert.Single(part.Gates);
                Assert.Equal(3, gate.Count);
                Assert.All(part.Cards[gate.First..(gate.First + gate.Count)], card => Assert.Equal(gate.Position, card.Position));
            }
            // Bounds reach around the cards, so they show up in time.
            Assert.True(far.Max.Y >= 0.8f);
        }

        static string Key(GpuDrawInstance card) => FormattableString.Invariant($"{card.Position} {card.MaterialKind} {card.Width} {card.Height}") + Convert.ToHexString(System.Runtime.InteropServices.MemoryMarshal.AsBytes<GpuDrawInstance>(new[] { card }));
    }

    /// <summary>What the cards are made of derives the region again; repainting an atlas does not.</summary>
    [Fact]
    public void OnlyWhatTheCellsDependOnDerivesThemAgain()
    {
        var tiles = Write("own.tiles", File.ReadAllText(DressingText.Tiles));
        var atlas = _folder.PathOf("own.png");
        PngWriter.Write(atlas, 64, 64, new byte[64 * 64 * 4]);
        var head = DressingText.Head(tiles, atlas);
        var path = Write("yard.dressing", head + DressingText.Cross("fern.0001", Vector3.Zero));
        Assert.Contains("1 region(s) derived", Open(), StringComparison.Ordinal);
        Assert.Contains("0 region(s) derived", Open(), StringComparison.Ordinal);

        PngWriter.Write(atlas, 64, 64, Enumerable.Repeat((byte)200, 64 * 64 * 4).ToArray());
        Assert.Contains("0 region(s) derived", Open(), StringComparison.Ordinal);
        PngWriter.Write(atlas, 128, 64, new byte[128 * 64 * 4]);
        Assert.Contains("1 region(s) derived", Open(), StringComparison.Ordinal);
        Write("own.tiles", File.ReadAllText(tiles).Replace("tile.fern_a.pivot = ", "tile.fern_a.pivot =  ", StringComparison.Ordinal));
        Assert.Contains("1 region(s) derived", Open(), StringComparison.Ordinal);
        Write("yard.dressing", head + DressingText.Cross("fern.0001", Vector3.UnitX));
        Assert.Contains("1 region(s) derived", Open(), StringComparison.Ordinal);

        string Open() => DerivedBy(log => _folder.Open(null, log, ("yard", Yard("yard", 60f, path))));
    }

    [Fact]
    public void RegionsShareTheAtlasesAndAMissingFileIsAWarning()
    {
        var atlas = _folder.PathOf("own.png");
        PngWriter.Write(atlas, 64, 64, new byte[64 * 64 * 4]);
        var a = Write("a.dressing", DressingText.Head() + DressingText.Cross("fern.0001", Vector3.Zero));
        var b = Write("b.dressing", DressingText.Head(foliage: atlas) + DressingText.Cross("fern.0001", new Vector3(100f, 0f, 0f)));
        var error = Assert.Throws<FormatException>(() => _folder.Open(null, new StringWriter(), ("a", Yard("a", 60f, a)), ("b", Yard("b", 60f, b, 100f))));
        Assert.Contains("own.png", error.Message, StringComparison.Ordinal);
        Assert.Contains("b.scene", error.Message, StringComparison.Ordinal);

        WorldContent? world = null;
        var log = DerivedBy(writer => world = _folder.Open(null, writer, ("a", Yard("a", 60f, _folder.PathOf("none.dressing")))));
        Assert.Contains("none.dressing' not found", log, StringComparison.Ordinal);
        Assert.Null(WorldDressing.Create(world!, new Scene("empty"), StreamedView.Colours, TextWriter.Null));
    }

    /// <summary>The gates take away the same cards and fade the same decals as in a single scene with the same field.</summary>
    [Fact]
    public void GatesThinLikeInASingleScene()
    {
        var text = new StringBuilder(DressingText.Head() + "moisture.decal.puddle = 0.1 0.9\nmoisture.foliage.fern = 0.1 0.9\n");
        for (var i = 0; i < 400; i++)
        {
            var p = new Vector3(i % 20 * 2.3f - 22f, 0f, i / 20 * 2.3f - 22f);
            text.Append(DressingText.Cross($"fern.{i:0000}", p)).Append(DressingText.Flat($"litter.{i:0000}", p)).Append(DressingText.Puddle($"puddle.{i:0000}", p));
        }
        var path = Write("yard.dressing", text.ToString());
        var damp = WorldMoistureTests.Source("wet", new Vector3(-6f, 0f, 3f), "point", 14f, 1f);
        var settings = new MoistureSettings(0.05f, new Vector4(0f, 10f, 1f, 1f), 0.5f);
        var world = _folder.Open(null, new StringWriter(), settings, ("yard", Yard("yard", 60f, path) + damp));
        var scene = new Scene("streamed");
        var dressing = WorldDressing.Create(world, scene, StreamedView.Colours, TextWriter.Null)!;
        var parts = world.Parts.Select((part, i) => dressing.Prepare(i, part, world.LoadPart(part, true).Dressing)).OfType<DressedPart>().ToArray();

        var single = DressingFile.Read(text.ToString(), path);
        MoistureData.ApplyGates(single.Cards, single.Gates, single.Decals, world.Moisture!.Evaluate);
        Assert.InRange(single.Cards.Count, 500, 1500);
        Assert.InRange(single.Decals.Count, 50, 399);
        var cards = parts.SelectMany(part => part.Runs).SelectMany(run => run.Cells.SelectMany((cell, i) => run.Cards.AsSpan(i * InstanceLayout.GroupSize, (int)cell.Count).ToArray())).ToArray();
        Assert.Equal(single.Cards.Count, parts.Sum(part => part.Cards));
        Assert.Equal(single.Cards.Select(card => (card.Kind, card.Position)).OrderBy(card => card.ToString(), StringComparer.Ordinal), cards.Select(card => (card.Kind, card.Position)).OrderBy(card => card.ToString(), StringComparer.Ordinal));
        Assert.All(cards, card => Assert.Equal("dressing.leaf", scene.Materials[card.Material].Name));
        Assert.Equal(single.Decals.OrderBy(decal => decal.Name, StringComparer.Ordinal), parts.SelectMany(part => part.Decals).OrderBy(decal => decal.Name, StringComparer.Ordinal));
    }

    [Fact]
    public void GatesWithoutAFieldThinNothingAndSayWhy()
    {
        var path = Write("yard.dressing", DressingText.Head() + DressingText.Cross("fern.0001", Vector3.Zero) + "moisture.foliage.fern = 0.2 0.8\n");
        var world = _folder.Open(null, new StringWriter(), ("yard", Yard("yard", 60f, path)));
        using var log = new StringWriter();
        var dressing = WorldDressing.Create(world, new Scene("streamed"), StreamedView.Colours, log)!;
        Assert.Contains("no moisture.* keys", log.ToString(), StringComparison.Ordinal);
        var part = world.Parts.Select((info, i) => (info, i)).Single(item => item.info.Dressing.Any);
        Assert.Equal(3, dressing.Prepare(part.i, part.info, world.LoadPart(part.info, true).Dressing)!.Cards);
    }

    /// <summary>Places do not overlap, and a world too big for the instance buffer loses cards of some cells but no decals.</summary>
    [Fact]
    public void PartsBeyondTheRoomKeepTheirDecals()
    {
        const int Side = 53;
        var text = new StringBuilder(DressingText.Head());
        for (var i = 0; i < Side * Side; i++)
        {
            var p = new Vector3((i % Side - Side / 2) * 16f + 8f, 0f, (i / Side - Side / 2) * 16f + 8f);
            text.Append(DressingText.Cross($"fern.{i:0000}", p)).Append(DressingText.Hang($"vine.{i:0000}", p)).Append(DressingText.Flat($"ivy.{i:0000}", p)).Append(DressingText.Puddle($"puddle.{i:0000}", p));
        }
        var world = _folder.Open(null, new StringWriter(), ("yard", Yard("yard", 900f, Write("yard.dressing", text.ToString()))));
        var scene = new Scene("streamed");
        using var log = new StringWriter();
        var dressing = WorldDressing.Create(world, scene, StreamedView.Colours, log)!;
        var room = scene.DressingRoom!;
        Assert.InRange(room.Groups, InstanceLayout.MaxGroups - 2, InstanceLayout.MaxGroups);
        Assert.Equal(Side * Side, room.Decals);
        var places = new HashSet<(InstanceKind, int)>();
        var bare = 0;
        for (var i = 0; i < world.Parts.Count; i++)
        {
            var part = dressing.Prepare(i, world.Parts[i], world.LoadPart(world.Parts[i], true).Dressing)!;
            Assert.Single(part.Decals);
            bare += part.Runs.Length == 0 ? 1 : 0;
            foreach (var run in part.Runs)
            {
                Assert.InRange(run.FirstGroup, 0, room.GroupsOf(run.Kind) - 1);
                Assert.True(places.Add((run.Kind, run.FirstGroup)), $"{run.Kind} group {run.FirstGroup} is taken twice");
            }
        }
        Assert.Equal(Side * Side - InstanceLayout.MaxGroups / 3, bare);
        Assert.Contains($"{bare} part(s) of the world are shown without cards", log.ToString(), StringComparison.Ordinal);
    }
}

/// <summary>Dressing of a streamed world on a real device.</summary>
[Trait("Category", "Gpu")]
[Collection(GpuCollection.Name)]
public sealed class WorldDressingGpuTests : IDisposable
{
    private const int Size = 192;
    private const string Overgrown = "testbed/assets/worlds/overgrown_rooms/overgrown_rooms.world";

    private static readonly CameraPose Hall = new(new Vector3(-6.5f, 2.6f, 4.5f), -1.13f, -0.14f);

    /// <summary>Without wind, which moves the cards from frame to frame.</summary>
    private static readonly RenderSettings Still = new() { WindStrength = 0f };

    private readonly RainWorldFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static WorldPresentation Present(OpenWorld rooms, bool waitForAll) => new(rooms.Content, StreamedView.Colours, rooms.Queue, waitForAll, rooms.Log) { Scene = { PaletteOpen = StreamedView.Colours, PaletteClosed = StreamedView.Colours } };

    /// <summary>Out of view distance the cards and decals are gone, also while their part lingers; back again the picture is the same to the byte.</summary>
    [Fact]
    public void DressingLeavesWithItsCellsAndComesBackTheSame()
    {
        using var rooms = new OpenWorld(Path.Combine(TestRepo.Root, Overgrown));
        var presentation = Present(rooms, true);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Size, Size);
        using var readback = new Readback(gpu, Size, Size);
        var settings = Still;
        // From here the rooms are ahead, but beyond their view distance.
        var away = new CameraPose(new Vector3(300f, 2.6f, 0f), MathF.PI / 2f, 0f);
        using (var renderer = new Renderer(gpu, presentation.Scene, target.Format, TextWriter.Null))
        {
            renderer.Render(target, away, settings, readback);
            var empty = (byte[])readback.Pixels.Clone();
            renderer.Render(target, Hall, settings, readback);
            var first = (byte[])readback.Pixels.Clone();
            var shown = presentation.Stats with { UploadedBytes = 0 };
            Assert.True(shown.Cards > 1000 && shown.Decals > 100, $"{shown}");
            foreach (var frames in (int[])[1, WorldPresentation.LingerFrames + 2])
            {
                for (var i = 0; i < frames; i++)
                    renderer.Render(target, away, settings, readback);
                Assert.Equal((0, 0), (presentation.Stats.Cards, presentation.Stats.Decals));
                Assert.Equal(empty, readback.Pixels);
                renderer.Render(target, Hall, settings, readback);
                Assert.Equal(shown, presentation.Stats with { UploadedBytes = 0 });
                Assert.Equal(first, readback.Pixels);
            }
        }
        Assert.Equal(0, gpu.ErrorCount);
    }

    [Fact]
    public void ThePictureDoesNotDependOnWhatLoadedFirst()
    {
        var settings = Still;
        using var rooms = new OpenWorld(Path.Combine(TestRepo.Root, Overgrown), 10);
        var presentation = Present(rooms, false);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Size, Size);
        using var readback = new Readback(gpu, Size, Size);
        using (var renderer = new Renderer(gpu, presentation.Scene, target.Format, TextWriter.Null))
        {
            // The corridor first, then the hall, with the corridor's parts lingering.
            renderer.Render(target, Hall with { Position = new Vector3(90f, 2f, 0f) }, settings, null);
            for (var i = 0; i < 2000 && (i == 0 || presentation.Stats.Shown < presentation.Stats.Wanted); i++)
            {
                renderer.Render(target, Hall, settings, null);
                Thread.Sleep(5);
            }
            Assert.Equal(presentation.Stats.Wanted, presentation.Stats.Shown);
            renderer.Render(target, Hall, settings, readback);
        }
        using var waiting = new OpenWorld(Path.Combine(TestRepo.Root, Overgrown));
        var reference = Headless.Render(Present(waiting, true).Scene, Size, Size, settings, Hall, log: TextWriter.Null);
        Assert.Equal(reference.Pixels, readback.Pixels);
        Assert.Equal(0, gpu.ErrorCount);
    }

    /// <summary>The same yard as one scene and streamed: cards that share a depth may swap, the rest is the same.</summary>
    [Fact]
    public void StreamedAndSingleSceneLookAlike()
    {
        var text = new StringBuilder(DressingText.Head());
        for (var i = 0; i < 100; i++)
        {
            // Across the borders of four cells.
            var p = new Vector3(i % 10 * 1.5f - 6.7f, 0f, i / 10 * 1.5f - 6.7f);
            text.Append(DressingText.Cross($"fern.{i:0000}", p)).Append(DressingText.Hang($"vine.{i:0000}", p with { Y = 3f }));
            if (i % 3 == 0)
                text.Append(DressingText.Puddle($"puddle.{i:0000}", p));
        }
        File.WriteAllText(_folder.PathOf("yard.dressing"), text.ToString());
        var yard = RainWorldFolder.Region("yard", new Vector3(0f, 5f, 0f), new Vector3(60f, 20f, 60f)) + RainWorldFolder.Box("ground", new Vector3(0f, -0.1f, 0f), new Vector3(15f, 0.2f, 15f)) + DressingText.Sun;
        var dressed = yard + DressingText.Entity("yard_dressing", _folder.PathOf("yard.dressing"));
        var camera = new CameraPose(new Vector3(0f, 4f, 12f), 0f, -0.3f);
        var settings = Still;

        var single = Single(dressed);
        var bare = Single(yard);
        using var queue = new LoadQueue();
        using var log = new StringWriter();
        var world = new WorldPresentation(_folder.Open(null, log, ("yard", dressed)), StreamedView.Colours, queue, true, log, true);
        world.Scene.PaletteOpen = world.Scene.PaletteClosed = StreamedView.Colours;
        var streamed = Headless.Render(world.Scene, 320, 180, settings, camera, log: TextWriter.Null).Pixels;
        StreamedView.Save("dressing", ("single", single), ("bare", bare), ("streamed", streamed));
        var (difference, dressing) = (StreamedView.Difference(single, streamed), StreamedView.Difference(single, bare));
        Assert.True(dressing > 5 && difference < dressing / 50, $"differs by {difference}, the dressing itself makes {dressing}");

        byte[] Single(string source)
        {
            var scene = SceneLoader.Load(TestScenes.Compose(source), TestRepo.Root, TextWriter.Null);
            scene.PaletteOpen = scene.PaletteClosed = StreamedView.Colours;
            DressingFile.ApplyIfPresent(scene, "test.scene", StreamedView.Colours, TextWriter.Null);
            return Headless.Render(scene, 320, 180, settings, camera, log: TextWriter.Null).Pixels;
        }
    }

    [Fact]
    public void OfTooManyDecalsTheNearestAreDrawn()
    {
        var text = new StringBuilder(DressingText.Head());
        for (var i = 0; i < 5000; i++)
            text.Append(DressingText.Puddle($"puddle.{i:0000}", new Vector3(i % 100 * 0.5f - 25f, 0f, i / 100 * 0.5f - 12f)));
        File.WriteAllText(_folder.PathOf("yard.dressing"), text.ToString());
        var yard = RainWorldFolder.Region("yard", new Vector3(0f, 5f, 0f), new Vector3(60f, 20f, 60f)) + RainWorldFolder.Box("ground", new Vector3(0f, -0.1f, 0f), new Vector3(55f, 0.2f, 30f)) + DressingText.Entity("yard_dressing", _folder.PathOf("yard.dressing"));
        using var queue = new LoadQueue();
        using var log = new StringWriter();
        var world = new WorldPresentation(_folder.Open(null, log, ("yard", yard)), StreamedView.Colours, queue, true, log, true);
        world.Scene.PaletteOpen = world.Scene.PaletteClosed = StreamedView.Colours;
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Size, Size);
        using (var renderer = new Renderer(gpu, world.Scene, target.Format, TextWriter.Null))
        {
            foreach (var x in (float[])[-25f, 25f])
            {
                var eye = new Vector3(x, 2f, 0f);
                renderer.Render(target, new CameraPose(eye, 0f, -0.5f), new RenderSettings(), null);
                Assert.Equal(WorldDressing.MaxDecals, world.Stats.Decals);
                Assert.Contains(world.Scene.Decals, decal => MathF.Abs(decal.World.Translation.X - x) < 1f);
                Assert.DoesNotContain(world.Scene.Decals, decal => MathF.Abs(decal.World.Translation.X - x) > 48f);
            }
        }
        Assert.Equal(0, gpu.ErrorCount);
        Assert.Single(log.ToString().Split('\n'), line => line.Contains("decals in view distance", StringComparison.Ordinal));
    }
}
