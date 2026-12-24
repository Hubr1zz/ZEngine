using System.Numerics;
using System.Runtime.InteropServices;

namespace ZEngine.Render;

/// <summary>
/// Template of a GPU-driven instance (S5). Decides the index template (strip segment count), the vertex math in
/// gpu_instances.wgsl and which draws the cull writes it into. Stored in bits 16..19 of
/// <see cref="GpuDrawInstance.MaterialKind"/>.
/// </summary>
public enum InstanceKind
{
    /// <summary>Quad lying on a surface (litter, wall ivy): one segment, no wind.</summary>
    Flat = 0,
    /// <summary>Upright card strip (cards and the three cards of a cross): three segments, sway weight s^2.</summary>
    Card = 1,
    /// <summary>Hanging strip: eight segments down the axis, sway weight s^1.5.</summary>
    Hang = 2,
    /// <summary>Grass blade generated on the GPU: four tapered segments, wind and interaction in the vertex shader.</summary>
    Blade = 3,
}

/// <summary>
/// WGSL <c>DrawInstance</c> (64 bytes): one GPU-driven instance, shared by dressing foliage and grass so both go through
/// the same cull and indirect draws. Directions are octahedral-packed unit vectors (<see cref="DrawInstancePacking"/>).
/// A slot with <see cref="Width"/> &lt;= 0 is empty (padding, rejected grass candidate).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuDrawInstance
{
    /// <summary>Anchor in world space: card bottom centre, hang top, flat centre, blade root.</summary>
    public Vector3 Position;
    public float Width;
    /// <summary>Growth axis (flat: image up on the surface).</summary>
    public uint Axis;
    /// <summary>Facing normal, perpendicular to the axis (flat: surface normal).</summary>
    public uint Facing;
    /// <summary>Shading normal (bent toward the light-catching side).</summary>
    public uint Shade;
    public float Height;
    /// <summary>Atlas rect origin (u0, v0), unorm16 x 2.</summary>
    public uint Uv0;
    /// <summary>Atlas rect size (du, dv), unorm16 x 2.</summary>
    public uint Uv1;
    /// <summary>Tip lean along the facing normal, in heights.</summary>
    public float Bend;
    /// <summary>unorm16 x 2: luminance multiplier x 0.5, wind phase 0..1.</summary>
    public uint Look;
    /// <summary>Bits 0..15 material index, bits 16..19 <see cref="InstanceKind"/>.</summary>
    public uint MaterialKind;
    /// <summary>Cull cell (filled by <see cref="InstanceLayout"/> or the grass generator).</summary>
    public uint Cell;
    /// <summary>Per-instance hash (grass distance thinning); 0 for dressing cards.</summary>
    public uint Seed;
    /// <summary>Reserved (grass: unused).</summary>
    public uint Extra;

    public readonly InstanceKind Kind => (InstanceKind)((MaterialKind >> 16) & 0xF);

    public readonly int Material => (int)(MaterialKind & 0xFFFF);

    public readonly bool IsEmpty => Width <= 0f || Height <= 0f;

    /// <summary>The same instance when its material index counts from <paramref name="first"/> on.</summary>
    public readonly GpuDrawInstance ShiftMaterial(int first) => this with { MaterialKind = PackMaterialKind(Material + first, Kind) };

    public static uint PackMaterialKind(int material, InstanceKind kind) => (uint)(material & 0xFFFF) | ((uint)kind << 16);
}

/// <summary>Bit-exact C# versions of the WGSL pack/unpack built-ins and the octahedral direction encoding used by <see cref="GpuDrawInstance"/>.</summary>
public static class DrawInstancePacking
{
    /// <summary>WGSL pack2x16snorm.</summary>
    public static uint PackSnorm2x16(float x, float y) => SnormBits(x) | (SnormBits(y) << 16);

    /// <summary>WGSL pack2x16unorm.</summary>
    public static uint PackUnorm2x16(float x, float y) => UnormBits(x) | (UnormBits(y) << 16);

    public static Vector2 UnpackSnorm2x16(uint value) => new(MathF.Max((short)(value & 0xFFFF) / 32767f, -1f), MathF.Max((short)(value >> 16) / 32767f, -1f));

    public static Vector2 UnpackUnorm2x16(uint value) => new((value & 0xFFFF) / 65535f, (value >> 16) / 65535f);

    /// <summary>Octahedral encoding of a unit vector into snorm16 x 2.</summary>
    public static uint OctEncode(Vector3 n)
    {
        var sum = MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z);
        var p = new Vector2(n.X, n.Y) / sum;
        if (n.Z < 0f)
            p = new Vector2((1f - MathF.Abs(p.Y)) * SignNotZero(p.X), (1f - MathF.Abs(p.X)) * SignNotZero(p.Y));
        return PackSnorm2x16(p.X, p.Y);
    }

    /// <summary>Decodes <see cref="OctEncode"/> (gpu_instances.wgsl oct_decode).</summary>
    public static Vector3 OctDecode(uint value)
    {
        var p = UnpackSnorm2x16(value);
        var n = new Vector3(p.X, p.Y, 1f - MathF.Abs(p.X) - MathF.Abs(p.Y));
        var t = MathF.Max(-n.Z, 0f);
        n.X += n.X >= 0f ? -t : t;
        n.Y += n.Y >= 0f ? -t : t;
        return Vector3.Normalize(n);
    }

    private static float SignNotZero(float v) => v >= 0f ? 1f : -1f;

    private static uint SnormBits(float v) => (ushort)(short)MathF.Round(Math.Clamp(v, -1f, 1f) * 32767f);

    private static uint UnormBits(float v) => (uint)MathF.Round(Math.Clamp(v, 0f, 1f) * 65535f);
}
