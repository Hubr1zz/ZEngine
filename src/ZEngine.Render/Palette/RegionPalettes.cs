using System.Numerics;
using System.Text;
using ZEngine.Core.Scenes;

namespace ZEngine.Render;

/// <summary>A palette in both louver states.</summary>
public readonly record struct PalettePair(Palette Open, Palette Closed);

/// <summary>What a scene is drawn with: the palettes of the parameter file and those its regions have instead.</summary>
public readonly record struct PaletteSet(Palette Open, Palette Closed, RegionPalettes Regions);

/// <summary>A region with the palettes it shows. <paramref name="Slot"/>: 0 = the world's, n = <see cref="RegionPalettes.Pairs"/>[n - 1].</summary>
public sealed record PaletteRegion(string Name, Vector3 Min, Vector3 Max, int Slot, float Blend)
{
    internal float Volume => (Max.X - Min.X) * (Max.Y - Min.Y) * (Max.Z - Min.Z);
}

/// <summary>The part of a region's face that lies against another region with other palettes; they mix up to <paramref name="HalfWidth"/> from it.</summary>
/// <param name="A">Index in <see cref="RegionPalettes.Regions"/> of the region whose face it is.</param>
/// <param name="B">Index of the region behind the face.</param>
public readonly record struct PaletteBorder(Vector3 Min, Vector3 Max, int A, int B, float HalfWidth);

/// <summary>A row number that means something else in a region's palette than in the world's; null = no such row there.</summary>
public readonly record struct PaletteRowDifference(int Row, string? Expected, string? Found);

/// <summary>Why a region is drawn with the world's palettes although its text names others (<see cref="PaletteSource.IsLenient"/>).</summary>
/// <param name="Region">Id of the region's entity.</param>
/// <param name="Field">Field of <see cref="PaletteComponent"/> it is about: <c>open</c> or <c>closed</c>.</param>
/// <param name="Reference">The palette as the text names it.</param>
/// <param name="Rows">The rows that differ from the world's; empty when the file cannot be read, then <paramref name="Message"/> says why.</param>
public sealed record PaletteProblem(string Region, string Field, string Reference, string Message, IReadOnlyList<PaletteRowDifference> Rows);

/// <summary>The palettes of a place: <paramref name="Weight"/> (at most a half) of <paramref name="Other"/>, the rest <paramref name="Slot"/>.</summary>
public readonly record struct PaletteMix(int Slot, int Other, float Weight);

/// <summary>
/// The palettes of the regions of a scene (预研规划 第 3 节"区域调色板"). Surfaces and the air take the palettes of the
/// region they are in; near a face between two regions the two mix, half and half on the face, by smoothstep over half the
/// blend width on both sides (the smaller blend of the two). Faces with nothing behind them do not mix. Immutable;
/// <c>palettes_at</c> in scene_common.wgsl is the same as <see cref="At"/>.
/// </summary>
public sealed class RegionPalettes
{
    /// <summary>MAX_PALETTE_REGIONS and MAX_PALETTE_BORDERS of common.wgsl: what one frame knows. Larger worlds show the nearest regions.</summary>
    public const int MaxRegions = 32;
    public const int MaxBorders = 48;

    /// <summary>Pairs besides the world's that fit the palette texture (256 array layers, two per pair).</summary>
    public const int MaxPairs = 127;

    /// <summary>Boxes this close (m) touch, and thinner overlaps are none: places are written in decimals.</summary>
    private const float Tolerance = 0.01f;

    public static readonly RegionPalettes None = new([]);

    private readonly PaletteRegion[] _regions;
    private readonly PaletteBorder[] _borders;
    private readonly PalettePair[] _pairs;

    // Working memory of Write.
    private readonly float[] _distances;
    private readonly int[] _nearest;
    private readonly int[] _placeOf;
    private readonly float[] _faceDistances;
    private readonly int[] _nearestFaces;

    /// <param name="regions">All regions of the scene; null palettes = the world's.</param>
    public RegionPalettes(IEnumerable<(string Name, Vector3 Min, Vector3 Max, PalettePair? Palettes, float Blend)> regions, IReadOnlyList<PaletteProblem>? problems = null)
    {
        Problems = problems ?? [];
        var pairs = new List<PalettePair>();
        var all = new List<PaletteRegion>();
        foreach (var (name, min, max, palettes, blend) in regions)
            all.Add(new PaletteRegion(name, min, max, SlotOf(pairs, palettes), blend));
        // The order of RegionMap.RegionAt: where regions overlap the smallest wins, then the first by id.
        _regions = pairs.Count == 0 ? [] : [.. all.OrderBy(region => region.Volume).ThenBy(region => region.Name, StringComparer.Ordinal)];
        _pairs = [.. pairs];
        if (_pairs.Length > MaxPairs)
            throw new FormatException($"the regions of a world can have at most {MaxPairs} different palettes, these have {_pairs.Length}");
        _borders = [.. Borders(_regions)];
        _distances = new float[_regions.Length];
        _nearest = new int[_regions.Length];
        _placeOf = new int[_regions.Length];
        _faceDistances = new float[_borders.Length];
        _nearestFaces = new int[_borders.Length];
    }

    /// <summary>The smallest first; empty when all of them show the world's palettes.</summary>
    public IReadOnlyList<PaletteRegion> Regions => _regions;

    /// <summary>The palettes besides the world's, each pair once.</summary>
    public IReadOnlyList<PalettePair> Pairs => _pairs;

    public IReadOnlyList<PaletteBorder> Faces => _borders;

    /// <summary>Palettes of regions that cannot be used; only when asked for with <c>isLenient</c>.</summary>
    public IReadOnlyList<PaletteProblem> Problems { get; }

    /// <summary>The palettes of the regions of <paramref name="scene"/>, read by <paramref name="load"/> from the paths in its text; a region that names those of <paramref name="world"/> has none of its own.</summary>
    /// <param name="isLenient">A region whose palettes cannot be used takes those of the world and is listed in <see cref="Problems"/> (the editor); otherwise that is an error.</param>
    /// <param name="read">In place of the component in the text: what a region would look like with other palettes.</param>
    public static RegionPalettes FromScene(ComposedScene? scene, PalettePair world, Func<string, Palette> load, bool isLenient = false, Func<ComposedEntity, PaletteComponent>? read = null)
    {
        if (scene == null || !scene.Each<PaletteComponent>().Any())
            return None;
        read ??= entity => entity.Get<PaletteComponent>();
        if (isLenient)
            return FromSceneLeniently(scene, world, load, read);
        foreach (var (entity, component) in scene.Each<PaletteComponent>())
        {
            if (!entity.Has<RegionComponent>())
                throw new FormatException($"{entity.Id}: palette belongs on the entity with the 'region'");
            if (component.Open.Length == 0 && component.Closed.Length > 0)
                throw new FormatException($"{entity.Id}: palette.closed needs palette.open");
        }
        return new RegionPalettes(RegionMap.FromScene(scene).Regions.Select(region =>
        {
            var entity = scene.Find(region.Id)!;
            var component = entity.Has<PaletteComponent>() ? read(entity) : new PaletteComponent();
            PalettePair? pair = null;
            if (component.Open.Length > 0)
                pair = new PalettePair(load(component.Open), load(component.Closed.Length > 0 ? component.Closed : component.Open));
            return (region.Name, region.Min, region.Max, pair == world ? null : pair, component.Blend);
        }));
    }

    private static RegionPalettes FromSceneLeniently(ComposedScene scene, PalettePair world, Func<string, Palette> load, Func<ComposedEntity, PaletteComponent> read)
    {
        // Without a region (in a prefab, or on the wrong entity) nothing takes the palettes.
        if (!scene.Each<RegionComponent>().Any())
            return None;
        var problems = new List<PaletteProblem>();
        var regions = new List<(string Name, Vector3 Min, Vector3 Max, PalettePair? Palettes, float Blend)>();
        foreach (var region in RegionMap.FromScene(scene).Regions)
        {
            var entity = scene.Find(region.Id)!;
            var component = entity.Has<PaletteComponent>() ? read(entity) : new PaletteComponent();
            PalettePair? pair = null;
            if (component.Open.Length > 0)
            {
                var open = Usable(entity.Id, "open", component.Open);
                var closed = component.Closed.Length > 0 ? Usable(entity.Id, "closed", component.Closed) : open;
                if (open != null && closed != null)
                    pair = new PalettePair(open, closed);
            }
            else if (component.Closed.Length > 0)
                problems.Add(new PaletteProblem(entity.Id, "open", "", "palette.closed needs palette.open", []));
            regions.Add((region.Name, region.Min, region.Max, pair == world ? null : pair, component.Blend));
        }
        return new RegionPalettes(regions, problems);

        Palette? Usable(string region, string field, string reference)
        {
            try
            {
                var palette = load(reference);
                var rows = RowDifferences(world.Open, palette);
                if (rows.Count == 0)
                    return palette;
                problems.Add(new PaletteProblem(region, field, reference, "the rows differ from those of the world", rows));
            }
            catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException)
            {
                problems.Add(new PaletteProblem(region, field, reference, e.Message, []));
            }
            return null;
        }
    }

    /// <summary>
    /// Throws when the palettes of one world do not number their rows alike: a material names its row once, and mixing row n
    /// of two palettes only means something when both hold the same thing there.
    /// </summary>
    public static void CheckRows(IReadOnlyList<(string Source, Palette Palette)> palettes)
    {
        var (first, reference) = palettes[0];
        var problems = new StringBuilder();
        for (var i = 1; i < palettes.Count; i++)
        {
            var (source, palette) = palettes[i];
            foreach (var (row, expected, found) in RowDifferences(reference, palette))
                problems.Append($"\n  row {row}: {expected ?? "nothing"} in {first}, {found ?? "nothing"} in {source}");
        }
        if (problems.Length > 0)
            throw new FormatException("the palettes of a world must have the same rows:" + problems);
    }

    /// <summary>The row numbers that mean something else in <paramref name="palette"/> than in <paramref name="reference"/>.</summary>
    public static IReadOnlyList<PaletteRowDifference> RowDifferences(Palette reference, Palette palette)
    {
        if (palette == reference)
            return [];
        var differences = new List<PaletteRowDifference>();
        for (var index = 0; index < Palette.MaxRows; index++)
        {
            var expected = Describe(reference, index);
            var found = Describe(palette, index);
            if (expected != found)
                differences.Add(new PaletteRowDifference(index, expected, found));
        }
        return differences;
    }

    private static string? Describe(Palette palette, int index)
    {
        var row = palette.Rows.FirstOrDefault(row => row.Index == index);
        if (row == null)
            return null;
        return row.Secondary ? $"'{row.Name}' (secondary)" : $"'{row.Name}'";
    }

    /// <summary>The palettes at a point.</summary>
    public PaletteMix At(Vector3 p)
    {
        var (region, other, weight) = RegionsAt(p);
        return region == null ? default : new PaletteMix(region.Slot, other!.Slot, weight);
    }

    /// <summary>The region whose palettes hold at a point, and the neighbor whose palettes mix in with <c>Weight</c> (at most a half); both null when no region has palettes of its own.</summary>
    public (PaletteRegion? Region, PaletteRegion? Other, float Weight) RegionsAt(Vector3 p)
    {
        if (_regions.Length == 0)
            return default;
        var own = 0;
        var at = p;
        var nearest = float.MaxValue;
        for (var i = 0; i < _regions.Length && nearest > 0f; i++)
        {
            var q = Vector3.Clamp(p, _regions[i].Min, _regions[i].Max);
            var squared = Vector3.DistanceSquared(p, q);
            if (squared >= nearest)
                continue;
            nearest = squared;
            own = i;
            at = q;
        }
        var result = (_regions[own], _regions[own], 0f);
        var closest = float.MaxValue;
        foreach (ref readonly var face in _borders.AsSpan())
        {
            if (face.A != own && face.B != own)
                continue;
            var distance = Vector3.Distance(at, Vector3.Clamp(at, face.Min, face.Max));
            if (distance >= face.HalfWidth || distance >= closest)
                continue;
            closest = distance;
            var share = 0.5f - 0.5f * distance / face.HalfWidth;
            result = (_regions[own], _regions[face.A == own ? face.B : face.A], share * share * (3f - 2f * share));
        }
        return result;
    }

    /// <summary>Puts the regions into the frame uniforms: all of them, or in a larger world the nearest to the camera.</summary>
    public void Write(ref FrameUniforms frame, Vector3 camera)
    {
        var count = Math.Min(_regions.Length, MaxRegions);
        for (var i = 0; i < _regions.Length; i++)
        {
            _nearest[i] = i;
            _placeOf[i] = -1;
        }
        if (count < _regions.Length)
        {
            for (var i = 0; i < _regions.Length; i++)
                _distances[i] = Vector3.DistanceSquared(camera, Vector3.Clamp(camera, _regions[i].Min, _regions[i].Max));
            Array.Sort(_distances, _nearest);
            // Back into the order of size, which decides where regions overlap.
            Array.Sort(_nearest, 0, count);
        }
        for (var place = 0; place < count; place++)
        {
            var region = _regions[_nearest[place]];
            _placeOf[_nearest[place]] = place;
            frame.PaletteRegions[place] = new GpuPaletteRegion { Min = region.Min, Slot = (uint)region.Slot, Max = region.Max };
        }
        var faces = 0;
        for (var i = 0; i < _borders.Length; i++)
        {
            ref readonly var face = ref _borders[i];
            if (_placeOf[face.A] < 0 || _placeOf[face.B] < 0)
                continue;
            _nearestFaces[faces] = i;
            _faceDistances[faces++] = Vector3.DistanceSquared(camera, Vector3.Clamp(camera, face.Min, face.Max));
        }
        if (faces > MaxBorders)
        {
            Array.Sort(_faceDistances, _nearestFaces, 0, faces);
            faces = MaxBorders;
        }
        for (var place = 0; place < faces; place++)
        {
            ref readonly var face = ref _borders[_nearestFaces[place]];
            frame.PaletteBorders[place] = new GpuPaletteBorder { Min = face.Min, Regions = (uint)_placeOf[face.A] | (uint)_placeOf[face.B] << 16, Max = face.Max, HalfWidth = face.HalfWidth };
        }
        frame.PaletteRegionCount = (uint)count;
        frame.PaletteBorderCount = (uint)faces;
    }

    private static int SlotOf(List<PalettePair> pairs, PalettePair? palettes)
    {
        if (palettes is not { } pair)
            return 0;
        var index = pairs.IndexOf(pair);
        if (index >= 0)
            return index + 1;
        pairs.Add(pair);
        return pairs.Count;
    }

    // Where two regions overlap the first one owns the common part, so the faces between them are always those of the first.
    private static IEnumerable<PaletteBorder> Borders(PaletteRegion[] regions)
    {
        for (var a = 0; a < regions.Length; a++)
        {
            for (var b = a + 1; b < regions.Length; b++)
            {
                var (first, second) = (regions[a], regions[b]);
                var halfWidth = MathF.Min(first.Blend, second.Blend) * 0.5f;
                if (first.Slot == second.Slot || !(halfWidth > 0f))
                    continue;
                var min = Vector3.Max(first.Min, second.Min);
                var max = Vector3.Min(first.Max, second.Max);
                for (var axis = 0; axis < 3; axis++)
                {
                    var (u, v) = ((axis + 1) % 3, (axis + 2) % 3);
                    if (max[u] - min[u] < Tolerance || max[v] - min[v] < Tolerance)
                        continue;
                    if (second.Min[axis] < first.Min[axis] - Tolerance && second.Max[axis] > first.Min[axis] - Tolerance)
                        yield return Face(first.Min[axis]);
                    if (second.Max[axis] > first.Max[axis] + Tolerance && second.Min[axis] < first.Max[axis] + Tolerance)
                        yield return Face(first.Max[axis]);

                    PaletteBorder Face(float at)
                    {
                        var (low, high) = (min, max);
                        low[axis] = high[axis] = at;
                        return new PaletteBorder(low, high, a, b, halfWidth);
                    }
                }
            }
        }
    }
}
