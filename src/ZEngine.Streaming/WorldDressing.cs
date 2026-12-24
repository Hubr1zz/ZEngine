using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>Dressing of a part as the picture has it: thinned by the moisture, with materials of the scene.</summary>
internal sealed class DressedPart(CardRun[] runs, Decal[] decals)
{
    public CardRun[] Runs { get; } = runs;

    public Decal[] Decals { get; } = decals;

    public int Cards { get; } = runs.Sum(run => run.Cells.Sum(cell => (int)cell.Count));
}

/// <summary>
/// Cards and decals of the parts of a streamed world. Every part has a fixed place for its cards in the instance buffer
/// from the start: flat cards on one floor can have the same depth, then the later instance wins, so places given out on
/// demand would make the picture depend on what loaded first. Decals only add up, so their buffer is written anew whenever
/// other parts are shown.
/// </summary>
internal sealed class WorldDressing
{
    public const int MaxDecals = 4096;

    private static readonly InstanceKind[] _kinds = [InstanceKind.Flat, InstanceKind.Card, InstanceKind.Hang];

    private readonly WorldContent _content;
    private readonly TextWriter _log;

    /// <summary>By region: scene index of the first material of its dressing.</summary>
    private readonly int[] _firstMaterial;

    /// <summary>By part: the room in front of its own; null = its cards have none.</summary>
    private readonly DressingRoom?[] _places;
    private readonly List<DressedPart> _shown = [];
    private readonly List<Decal> _decals = [];

    private WorldDressing(WorldContent content, int[] firstMaterial, DressingRoom?[] places, TextWriter log)
    {
        _content = content;
        _firstMaterial = firstMaterial;
        _places = places;
        _log = log;
    }

    /// <summary>More decals in view distance than are drawn: which ones depends on the camera.</summary>
    public bool TooMany { get; private set; }

    /// <summary>Adds the atlases and materials of the dressing to <paramref name="scene"/> and says how much room it needs; null when no region has any.</summary>
    public static WorldDressing? Create(WorldContent content, Scene scene, Palette palette, TextWriter log)
    {
        if (content.Regions.FirstOrDefault(region => region.Index.Dressing != null)?.Index.Dressing is not { } common)
            return null;
        var atlas = DressingFile.LoadAtlases(scene, Path.GetFullPath(Path.Combine(content.AssetRoot, common.FoliageAtlas)), Path.GetFullPath(Path.Combine(content.AssetRoot, common.DecalAtlas)));
        var firstMaterial = new int[content.Regions.Count];
        for (var i = 0; i < firstMaterial.Length; i++)
        {
            firstMaterial[i] = scene.Materials.Count;
            AddMaterials(scene, content.Regions[i], palette, atlas);
        }
        if (content.Moisture == null && content.Regions.Any(region => region.Index.Dressing is { HasGates: true }))
            log.WriteLine(MoistureData.UnusedGates);

        var places = new DressingRoom?[content.Parts.Count];
        var used = new DressingRoom(0, 0, 0, 0);
        var bare = 0;
        for (var i = 0; i < places.Length; i++)
        {
            var room = content.Parts[i].Dressing.Room;
            if (used.Groups + room.Groups > InstanceLayout.MaxGroups)
            {
                used = used with { Decals = used.Decals + room.Decals };
                bare++;
                continue;
            }
            places[i] = used;
            used += room;
        }
        if (bare > 0)
            log.WriteLine($"dressing: warning: {bare} part(s) of the world are shown without cards, there is room for {InstanceLayout.MaxGroups} groups of {InstanceLayout.GroupSize}");
        scene.DressingRoom = used with { Decals = Math.Min(used.Decals, MaxDecals) };
        return new WorldDressing(content, firstMaterial, places, log);
    }

    private static void AddMaterials(Scene scene, RegionContent region, Palette palette, int atlas)
    {
        try
        {
            foreach (var material in region.Index.Dressing?.Materials ?? [])
                scene.Materials.Add(material.Resolve(palette, atlas));
        }
        catch (FormatException e)
        {
            throw new FormatException($"{region.Region.File.Path}: {e.Message}", e);
        }
    }

    /// <summary>What is uploaded for a part; null when it has no dressing. From any thread.</summary>
    /// <param name="part">Index of <paramref name="info"/> in <see cref="WorldContent.Parts"/>.</param>
    public DressedPart? Prepare(int part, PartInfo info, PartDressing? data)
    {
        if (data == null)
            return null;
        var cards = data.Cards.ToList();
        var decals = data.Decals.ToList();
        if (_content.Moisture is { } moisture)
            MoistureData.ApplyGates(cards, [.. data.Gates], decals, moisture.Evaluate);
        var runs = new List<CardRun>();
        if (_places[part] is { } place)
        {
            foreach (var kind in _kinds)
            {
                GpuDrawInstance[] ofKind = [.. cards.Where(card => card.Kind == kind).Select(card => card.ShiftMaterial(_firstMaterial[info.Region]))];
                if (ofKind.Length > 0)
                    runs.Add(CardRun.Create(kind, place.GroupsOf(kind), ofKind));
            }
        }
        return new DressedPart([.. runs], [.. decals]);
    }

    /// <summary>Shows the decals of <paramref name="shown"/>, in this order; when there are too many the nearest ones.</summary>
    public void Show(StreamedGeometry target, List<DressedPart> shown, Vector3 camera)
    {
        if (!TooMany && shown.SequenceEqual(_shown))
            return;
        _shown.Clear();
        _shown.AddRange(shown);
        _decals.Clear();
        foreach (var part in shown)
            _decals.AddRange(part.Decals);
        var tooMany = _decals.Count > MaxDecals;
        if (tooMany && !TooMany)
            _log.WriteLine($"stream: {_decals.Count} decals in view distance, only the nearest {MaxDecals} are drawn");
        TooMany = tooMany;
        if (tooMany)
        {
            Decal[] nearest = [.. _decals.OrderBy(decal => Vector3.DistanceSquared(camera, decal.World.Translation)).Take(MaxDecals)];
            _decals.Clear();
            _decals.AddRange(nearest);
        }
        target.ShowDecals(_decals);
    }

    /// <summary>Nothing is shown any more.</summary>
    public void Reset()
    {
        _shown.Clear();
        TooMany = false;
    }
}
