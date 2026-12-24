using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// A square heightfield on the xz plane: corner-aligned samples (sample (i, j) sits at <see cref="Min"/> + (i, j) x
/// <see cref="Size"/> / (resolution - 1)), bilinear in between. The ground mesh of a field scene puts its vertices on the
/// samples; grass and water read the same samples on the GPU (R32Float texture, manual bilinear, CPU mirror
/// <see cref="Sample"/>).
/// </summary>
public sealed class FieldGrid(Vector2 min, float size, int width, int height, float[] values)
{
    public Vector2 Min { get; } = min;

    public float Size { get; } = size;

    public int Width { get; } = width;

    public int Height { get; } = height;

    /// <summary>Row-major samples, row j = z.</summary>
    public float[] Values { get; } = values;

    public float At(int i, int j) => Values[Math.Clamp(j, 0, Height - 1) * Width + Math.Clamp(i, 0, Width - 1)];

    /// <summary>Bilinear value at world (x, z), clamped to the edge. Mirrors field_sample in grass_gen.wgsl.</summary>
    public float Sample(float x, float z)
    {
        var u = Math.Clamp((x - Min.X) / Size * (Width - 1), 0f, Width - 1);
        var v = Math.Clamp((z - Min.Y) / Size * (Height - 1), 0f, Height - 1);
        var i = Math.Min((int)u, Width - 2);
        var j = Math.Min((int)v, Height - 2);
        var fu = u - i;
        var fv = v - j;
        var top = At(i, j) + (At(i + 1, j) - At(i, j)) * fu;
        var bottom = At(i, j + 1) + (At(i + 1, j + 1) - At(i, j + 1)) * fu;
        return top + (bottom - top) * fv;
    }
}

/// <summary>Blade shape parameters of a <see cref="GrassField"/> (all in meters except the counts).</summary>
public readonly record struct GrassBlades(int Grid, float HeightMin, float HeightMax, float Width, float Bend, int Material);

/// <summary>
/// Grass of a field scene (S5): density (R) and dryness (G) maps over the field, blade parameters, the resident chunk
/// ring size. Chunks are <see cref="GpuDrivenSettings.CellSize"/> squares; chunk (cx, cz) holds a jittered
/// <see cref="GrassBlades.Grid"/>² grid of candidate blades, each kept with probability = density. Everything about a
/// blade derives from (cx, cz, index) and the maps, so a chunk regenerates identically whenever it re-enters the ring.
/// </summary>
public sealed class GrassField(FieldGrid ground, FieldGrid density, FieldGrid dryness, GrassBlades blades, int ringSize)
{
    public FieldGrid Ground { get; } = ground;

    public FieldGrid Density { get; } = density;

    public FieldGrid Dryness { get; } = dryness;

    public GrassBlades Blades { get; } = blades;

    /// <summary>Resident chunks per side (odd): the ring covers ringSize x CellSize meters around the camera.</summary>
    public int RingSize { get; } = ringSize;

    /// <summary>Instance slots per chunk: Grid² rounded up to whole cull workgroups.</summary>
    public int SlotCapacity => (Blades.Grid * Blades.Grid + InstanceLayout.GroupSize - 1) / InstanceLayout.GroupSize * InstanceLayout.GroupSize;

    /// <summary>Largest blade radius around its centre (instance_sphere) plus the interaction push.</summary>
    public float MaxBladeReach => Blades.HeightMax * 1.2f + Blades.Width * 2.5f;

    /// <summary>True when chunk (cx, cz) overlaps the field.</summary>
    public bool ChunkInField(int cx, int cz)
    {
        var size = GpuDrivenSettings.CellSize;
        var min = Ground.Min;
        return (cx + 1) * size > min.X && cx * size < min.X + Ground.Size && (cz + 1) * size > min.Y && cz * size < min.Y + Ground.Size;
    }

    /// <summary>Conservative bounds of chunk (cx, cz)'s blades (before wind), for the cull cell.</summary>
    public (Vector3 Min, Vector3 Max) ChunkBounds(int cx, int cz)
    {
        var size = GpuDrivenSettings.CellSize;
        var lowY = float.MaxValue;
        var highY = float.MinValue;
        // The heightfield is bilinear between samples, so its extremes over the chunk are at samples or chunk corners.
        var step = Ground.Size / (Ground.Width - 1);
        for (var z = cz * size; z <= (cz + 1) * size + step; z += step)
        {
            for (var x = cx * size; x <= (cx + 1) * size + step; x += step)
            {
                var y = Ground.Sample(MathF.Min(x, (cx + 1) * size), MathF.Min(z, (cz + 1) * size));
                lowY = MathF.Min(lowY, y);
                highY = MathF.Max(highY, y);
            }
        }
        var reach = MaxBladeReach;
        return (new Vector3(cx * size - reach, lowY - reach, cz * size - reach), new Vector3((cx + 1) * size + reach, highY + Blades.HeightMax + reach, (cz + 1) * size + reach));
    }
}

/// <summary>
/// CPU mirror of grass_gen.wgsl: the blade of candidate <c>index</c> in chunk (cx, cz). Integer hashing is exact on both
/// sides; float steps may differ by an ulp (GPU fused multiply-add), which tests tolerate.
/// </summary>
public static class GrassMath
{
    public static uint Pcg(uint value)
    {
        var state = value * 747796405u + 2891336453u;
        var word = ((state >> (int)((state >> 28) + 4u)) ^ state) * 277803737u;
        return (word >> 22) ^ word;
    }

    /// <summary>[0, 1) from the top 24 bits.</summary>
    public static float Unit(uint hash) => (hash >> 8) / 16777216f;

    public static uint ChunkHash(int cx, int cz, uint index) => Pcg(unchecked((uint)cx * 73856093u ^ (uint)cz * 19349663u ^ index * 83492791u));

    /// <summary>
    /// The blade of candidate <paramref name="index"/> of chunk (cx, cz), or an empty instance when the candidate is outside
    /// the field or rejected by the density map. <paramref name="keepValue"/> and <paramref name="density"/> return the
    /// acceptance test's inputs (kept when keepValue &lt; density) so tests can skip near-threshold candidates.
    /// </summary>
    public static GpuDrawInstance Blade(GrassField field, int cx, int cz, uint index, out float keepValue, out float density)
    {
        keepValue = 1f;
        density = 0f;
        var blades = field.Blades;
        var grid = (uint)blades.Grid;
        if (index >= grid * grid)
            return default;
        var h1 = ChunkHash(cx, cz, index);
        var h2 = Pcg(h1);
        var h3 = Pcg(h2);
        var h4 = Pcg(h3);
        var h5 = Pcg(h4);
        var h6 = Pcg(h5);
        var size = GpuDrivenSettings.CellSize;
        var step = size / blades.Grid;
        var x = cx * size + (index % grid + Unit(h1)) * step;
        var z = cz * size + (index / grid + Unit(h2)) * step;
        var min = field.Ground.Min;
        if (x < min.X || z < min.Y || x > min.X + field.Ground.Size || z > min.Y + field.Ground.Size)
            return default;
        density = Math.Clamp(field.Density.Sample(x, z), 0f, 1f);
        keepValue = Unit(h3);
        if (keepValue >= density)
            return default;
        var y = field.Ground.Sample(x, z);
        var height = (blades.HeightMin + (blades.HeightMax - blades.HeightMin) * Unit(h4)) * (0.55f + 0.45f * density);
        var yaw = Unit(h5) * MathF.Tau;
        var facing = new Vector3(MathF.Cos(yaw), 0f, MathF.Sin(yaw));
        var dryness = Math.Clamp(field.Dryness.Sample(x, z), 0f, 1f);
        var luminance = 0.8f + 0.4f * Unit(h6);
        var bend = blades.Bend * (0.4f + 0.6f * Unit(h6 ^ 0x9E3779B9u));
        return new GpuDrawInstance
        {
            Position = new Vector3(x, y, z),
            Width = blades.Width * (0.75f + 0.5f * Unit(h4 ^ 0x85EBCA6Bu)),
            Axis = DrawInstancePacking.OctEncode(Vector3.UnitY),
            Facing = DrawInstancePacking.OctEncode(facing),
            Shade = DrawInstancePacking.OctEncode(Vector3.Normalize(Vector3.UnitY + facing * 0.35f)),
            Height = height,
            Bend = bend,
            Look = DrawInstancePacking.PackUnorm2x16(luminance * 0.5f, Unit(Pcg(h6))),
            MaterialKind = GpuDrawInstance.PackMaterialKind(blades.Material, InstanceKind.Blade),
            Seed = Pcg(h5 ^ 0xC2B2AE35u),
            Extra = (uint)MathF.Round(dryness * 255f),
        };
    }
}
