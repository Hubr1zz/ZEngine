using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Core.Scenes;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>
/// The moisture field of an opened world (docs/雨淋潮湿.md 12.3), computed a tile at a time from any thread; cheap enough
/// not to be cached. The formula is that of <see cref="MoistureField"/>, with two differences: base and height ramp may
/// come from the region (<see cref="RegionMoistureComponent"/>, blended over <see cref="Blend"/> at its bounds), and a
/// source ends <see cref="Reach"/> radii away, a plane also that far outside the region it is written in.
/// </summary>
public sealed class WorldMoisture
{
    /// <summary>Radii after which a source is left out; its weight is below 1/8000 there.</summary>
    private const float Reach = 3f;

    /// <summary>Width (m) of the change at the bounds of a region, half of it on either side.</summary>
    private const float Blend = 2f;

    private const int TileCells = MoistureWindow.TileCells;

    /// <param name="Min">The region of a plane; unlimited for the others, which end by their distance.</param>
    internal readonly record struct Source(MoistureSource Value, Vector3 Min, Vector3 Max)
    {
        public bool Touches(Vector3 min, Vector3 max)
        {
            var reach = new Vector3(Reach * Value.Radius);
            return Value.Kind switch
            {
                MoistureKind.Plane => Overlap(Min - reach, Max + reach, min, max),
                MoistureKind.Point => Overlap(Value.A - reach, Value.A + reach, min, max),
                _ => Overlap(Vector3.Min(Value.A, Value.B) - reach, Vector3.Max(Value.A, Value.B) + reach, min, max),
            };
        }

        public float Weight(Vector3 p)
        {
            var distance = MoistureField.Distance(Value, p);
            var squared = distance * distance;
            if (Value.Kind == MoistureKind.Plane)
                squared += Vector3.DistanceSquared(p, Vector3.Clamp(p, Min, Max));
            squared /= Value.Radius * Value.Radius;
            return squared > Reach * Reach ? 0f : MathF.Exp(-squared);
        }
    }

    internal readonly record struct Own(Vector3 Min, Vector3 Max, float Base, Vector4 Height)
    {
        /// <summary>1 deep inside, 0.5 at the bounds, 0 outside.</summary>
        public float Weight(Vector3 p)
        {
            var inside = Vector3.Min(p - Min, Max - p);
            return Math.Clamp(MathF.Min(inside.X, MathF.Min(inside.Y, inside.Z)) / Blend + 0.5f, 0f, 1f);
        }
    }

    private readonly Source[] _sources;
    /// <summary>All regions, the smallest first: it wins where they overlap (<see cref="RegionMap.RegionAt"/>).</summary>
    private readonly Own[] _regions;

    public WorldMoisture(MoistureSettings settings, ComposedScene scene, RegionMap map)
    {
        Settings = settings;
        _sources = [.. scene.Each<MoistureSourceComponent>().Select(item => ReadSource(item.Entity, item.Component, map))];
        var own = new Dictionary<Region, RegionMoistureComponent>();
        foreach (var (entity, component) in scene.Each<RegionMoistureComponent>())
        {
            var region = map.Regions.FirstOrDefault(region => region.Id == entity.Id) ?? throw new FormatException($"{entity.Id}: region_moisture belongs on the entity with the 'region'");
            if (component.Height.Y <= component.Height.X)
                throw new FormatException($"{entity.Id}: region_moisture.height: y1 must exceed y0");
            own.Add(region, component);
        }
        _regions = [.. map.Regions.OrderBy(region => region.Volume).Select(region => own.TryGetValue(region, out var value) ? new Own(region.Min, region.Max, value.Base, value.Height) : new Own(region.Min, region.Max, settings.Base, settings.Height))];
        if (own.Count == 0)
            _regions = [];
    }

    public MoistureSettings Settings { get; }

    /// <summary>Working memory of <see cref="Fill"/>, reused from tile to tile by one thread at a time.</summary>
    public sealed class Buffers
    {
        internal readonly List<Source> Sources = [];
        internal readonly List<Own> Regions = [];

        /// <summary>The filled tile, x fastest, then y, then z.</summary>
        public byte[] Texels { get; } = new byte[MoistureWindow.BytesPerTile];
    }

    /// <summary>The field at a point, 0..1.</summary>
    public float Evaluate(Vector3 p) => Evaluate(p, _sources, _regions);

    public void Fill((int X, int Y, int Z) tile, Buffers buffers)
    {
        var cell = Settings.Cell;
        var min = new Vector3(tile.X, tile.Y, tile.Z) * (cell * TileCells);
        var max = min + new Vector3(cell * TileCells);
        buffers.Sources.Clear();
        buffers.Regions.Clear();
        foreach (var source in _sources)
        {
            if (source.Touches(min, max))
                buffers.Sources.Add(source);
        }
        var margin = new Vector3(Blend * 0.5f);
        foreach (var region in _regions)
        {
            if (Overlap(region.Min - margin, region.Max + margin, min, max))
                buffers.Regions.Add(region);
        }
        // Far from sources and bounds only the height matters.
        var isFlat = buffers.Sources.Count == 0 && (buffers.Regions.Count == 0 || IsInside(buffers.Regions[0], min, max));
        var sources = CollectionsMarshal.AsSpan(buffers.Sources);
        var regions = CollectionsMarshal.AsSpan(buffers.Regions);
        for (var y = 0; y < TileCells; y++)
        {
            var flat = isFlat ? Texel(Evaluate(min + new Vector3(0.5f, y + 0.5f, 0.5f) * cell, sources, regions)) : default;
            for (var z = 0; z < TileCells; z++)
            {
                var row = buffers.Texels.AsSpan((z * TileCells + y) * TileCells, TileCells);
                if (isFlat)
                {
                    row.Fill(flat);
                    continue;
                }
                for (var x = 0; x < TileCells; x++)
                    row[x] = Texel(Evaluate(min + new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) * cell, sources, regions));
            }
        }
    }

    private float Evaluate(Vector3 p, ReadOnlySpan<Source> sources, ReadOnlySpan<Own> regions)
    {
        var wet = 0f;
        var factor = 0f;
        var rest = 1f;
        foreach (var region in regions)
        {
            var share = MathF.Min(region.Weight(p), rest);
            wet += share * region.Base;
            factor += share * MoistureField.Ramp(region.Height, p.Y);
            rest -= share;
        }
        wet += rest * Settings.Base;
        factor += rest * MoistureField.Ramp(Settings.Height, p.Y);
        var dry = 1f;
        foreach (var source in sources)
        {
            var delta = source.Value.Delta * source.Weight(p);
            if (delta > 0f)
                wet += delta;
            else
                dry *= 1f + delta;
        }
        return Math.Clamp(wet * dry * factor, 0f, 1f);
    }

    private static byte Texel(float value) => (byte)MathF.Round(value * 255f);

    private static Source ReadSource(ComposedEntity entity, MoistureSourceComponent component, RegionMap map)
    {
        var source = MoistureField.ReadSource(entity, component);
        if (source.Kind == MoistureKind.Plane && map.Of(entity.Source.File) is { } region)
            return new Source(source, region.Min, region.Max);
        return new Source(source, new Vector3(float.MinValue), new Vector3(float.MaxValue));
    }

    private static bool IsInside(Own region, Vector3 min, Vector3 max) => region.Weight(min) >= 1f && region.Weight(max) >= 1f;

    private static bool Overlap(Vector3 minA, Vector3 maxA, Vector3 minB, Vector3 maxB) => minA.X < maxB.X && minA.Y < maxB.Y && minA.Z < maxB.Z && maxA.X > minB.X && maxA.Y > minB.Y && maxA.Z > minB.Z;
}
