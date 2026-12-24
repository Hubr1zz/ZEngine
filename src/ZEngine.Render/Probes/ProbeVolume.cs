using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// Baked probe grid (D22: scalar light, no RGB). Probe (x, y, z) sits at <see cref="Origin"/> + (x, y, z) x
/// <see cref="Spacing"/>; arrays are x fastest, then y, then z (the 3D texture layout). Per probe:
/// L1 spherical harmonics of the incident luminance (c0, cx, cy, cz; c_i = ∫ L(ω) Y_i(ω) dω, raw physical units) of the
/// lights and lamps for the louver open and closed states, the same of the sky alone at a radiance of 1 (D24: weather
/// scales it without a new bake), and <see cref="Aux"/> bytes: AO, validity (0/255), D22 secondary row index, row weight, and
/// <see cref="Walls"/>: how far the probe sees along the axes, so that light does not pass through walls.
/// A graded grid (<see cref="Bricks"/>) holds every probe too; the ones that were not baked are interpolated.
/// </summary>
public sealed class ProbeVolume
{
    public const int Coefficients = 4;
    public const int AuxBytes = 4;
    public const int WallBytes = 4;

    /// <summary>A probe sees at least one spacing far along an axis direction; smaller numbers count 1/<see cref="SightSteps"/> of it.</summary>
    public const int NoWall = 31;
    public const int SightSteps = 30;

    /// <summary>
    /// Weight factor of a corner that a wall or the surface itself hides from the lit point. Not 0: where every corner is
    /// hidden the ratios between them remain, instead of a black spot. scene_common.wgsl (PROBE_HIDDEN) mirrors it.
    /// </summary>
    public const float Hidden = 1e-9f;

    /// <summary>Further factor of a corner that sees the wall itself: one that only follows from its neighbors is the better guess when nothing else is left.</summary>
    public const float Walled = 1e-5f;

    /// <summary>
    /// A probe counts as in front of a surface from this many spacings on, gradually from its plane up: probes in the plane
    /// itself would come and go with the precision of the depth buffer. scene_common.wgsl (PROBE_FRONT) mirrors it.
    /// </summary>
    public const float Front = 0.1f;

    /// <summary>
    /// Lookups at a surface point also start this share of the spacing towards where it is seen from, which is open. Else a
    /// point in the corner of two walls, one of them in a plane of probes, may round into the cell behind that wall.
    /// scene_common.wgsl (PROBE_VIEW_BIAS) mirrors it.
    /// </summary>
    public const float ViewBias = 0.01f;

    /// <summary>Most sets of coefficients behind each other along z in the texture: louver open, sky, louver closed.</summary>
    public const int Layers = 3;

    /// <summary>Real SH basis constants: Y0 = 1 / (2 sqrt(pi)), Y1 = sqrt(3 / (4 pi)).</summary>
    public const float Y0 = 0.282094792f;
    public const float Y1 = 0.488602512f;

    public ProbeVolume(Vector3 origin, float spacing, int dimX, int dimY, int dimZ, ProbeBricks? bricks = null)
    {
        Origin = origin;
        Spacing = spacing;
        DimX = dimX;
        DimY = dimY;
        DimZ = dimZ;
        Bricks = bricks;
        ShOpen = new float[Count * Coefficients];
        ShClosed = ShOpen;
        Sky = new float[Count * Coefficients];
        Aux = new byte[Count * AuxBytes];
        Walls = new uint[Count];
        Array.Fill(Walls, uint.MaxValue);
    }

    public Vector3 Origin { get; }

    public float Spacing { get; }

    public int DimX { get; }

    public int DimY { get; }

    public int DimZ { get; }

    /// <summary>Which probes were baked and which are interpolated from them; null = all baked (probe.max_spacing off).</summary>
    public ProbeBricks? Bricks { get; }

    public int Count => DimX * DimY * DimZ;

    /// <summary>L1 coefficients without the sky, louver open (cookie openness 1).</summary>
    public float[] ShOpen { get; }

    /// <summary>L1 coefficients without the sky, louver closed (main light fully blocked by the cookie); the array of <see cref="ShOpen"/> unless <see cref="HasTwoStates"/>.</summary>
    public float[] ShClosed { get; private set; }

    /// <summary>L1 coefficients of the light from the sky (rays that leave the scene, sky panels) and its bounces, for probe.sky_radiance = 1.</summary>
    public float[] Sky { get; }

    /// <summary>The louver makes a difference (<see cref="SplitStates"/>).</summary>
    public bool HasTwoStates => ShClosed != ShOpen;

    /// <summary>Per probe: AO (0..255), validity (0 = inside geometry, 255 = valid), secondary row index, row weight (0..255).</summary>
    public byte[] Aux { get; }

    /// <summary>
    /// Per probe how far it sees along the axes (<see cref="NoWall"/>), five bits each: +x, -x, +y, -y, +z, -z from the lowest
    /// bit up. Rounded up, so that a wall never hides the side the probe is on; one thinner than 1/<see cref="SightSteps"/>
    /// of the spacing may let light through right beside it. Probes inside geometry have 0, interpolated ones no wall (they
    /// have no triangle within a cell).
    /// </summary>
    public uint[] Walls { get; }

    /// <summary>Gives the closed louver coefficients of its own.</summary>
    public void SplitStates() => ShClosed = new float[Count * Coefficients];

    public int Index(int x, int y, int z) => x + DimX * (y + DimY * z);

    public Vector3 Position(int x, int y, int z) => Origin + new Vector3(x, y, z) * Spacing;

    public Vector3 Position(int index) => Position(index % DimX, index / DimX % DimY, index / (DimX * DimY));

    /// <summary>
    /// Irradiance of L1 coefficients for normal <paramref name="n"/>: E = π c0 Y0 + 2π/3 Y1 (c · n). Opposite a strong
    /// directional source (a sky opening) this linear form goes negative over a wide range of normals, and clamping the
    /// result leaves black halos; the linear part is therefore first limited to |2π/3 Y1 c| ≤ π c0 Y0 (deringing), so E
    /// reaches 0 only exactly opposite the dominant direction. Distributions that never ring (uniform, a lit hemisphere)
    /// are unchanged. scene_common.wgsl (probe_irradiance) mirrors it.
    /// </summary>
    public static float Irradiance(ReadOnlySpan<float> sh, Vector3 n)
    {
        var mean = sh[0] * Y0;
        if (mean <= 0f)
            return 0f;
        var linear = new Vector3(sh[1], sh[2], sh[3]) * Y1;
        var limit = 1.5f * mean;
        var length = linear.Length();
        if (length > limit)
            linear *= limit / length;
        return MathF.Max(MathF.PI * mean + 2f * MathF.PI / 3f * Vector3.Dot(linear, n), 0f);
    }

    /// <summary>Mean incident radiance (L0 term) of L1 coefficients.</summary>
    public static float MeanRadiance(ReadOnlySpan<float> sh) => sh[0] * Y0;

    /// <summary>Irradiance at probe <paramref name="index"/> for normal <paramref name="n"/> under a sky of <paramref name="skyRadiance"/> (probe.sky_radiance).</summary>
    public float Irradiance(int index, Vector3 n, float skyRadiance, bool closed = false)
    {
        var lights = closed ? ShClosed : ShOpen;
        Span<float> sh = stackalloc float[Coefficients];
        for (var c = 0; c < Coefficients; c++)
            sh[c] = lights[index * Coefficients + c] + Sky[index * Coefficients + c] * skyRadiance;
        return Irradiance(sh, n);
    }

    public float Ao(int index) => Aux[index * AuxBytes] / 255f;

    public bool IsValid(int index) => Aux[index * AuxBytes + 1] != 0;

    /// <summary>Whether no wall is between a probe and the next one along <paramref name="axis"/>, as seen from the lower one and from the higher one.</summary>
    public bool IsOpenBetween(int low, int high, int axis) => Sight(low, axis, 0) == NoWall && Sight(high, axis, 1) == NoWall;

    /// <summary>How far a probe sees along an axis: <paramref name="side"/> 0 towards +, 1 towards -.</summary>
    public int Sight(int index, int axis, int side) => (int)(Walls[index] >> 10 * axis + 5 * side) & NoWall;

    /// <summary>Weight factor of a corner that is <paramref name="height"/> spacings in front of the surface (<see cref="Front"/>).</summary>
    public static float InFront(float height)
    {
        var t = Math.Clamp(height / Front, 0f, 1f);
        return MathF.Max(t * t * (3f - 2f * t), Hidden);
    }

    /// <summary>
    /// The corners (bit = dx + 2 dy + 4 dz) of the cell at probe (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>)
    /// that a wall hides from grid coordinates <paramref name="g"/>. Bits 8 to 15: along some axis the point is farther away
    /// than the probe sees. Outside the edge of a building a corner may see along all axes and still be behind the walls; so
    /// one that sees two hidden corners along the edges of the cell is hidden too: bits 0 to 7 have both.
    /// scene_common.wgsl (probe_hidden_corners) mirrors it.
    /// </summary>
    public int HiddenCorners(int x, int y, int z, Vector3 g)
    {
        var hidden = 0;
        var (freeX, freeY, freeZ) = (0, 0, 0);
        for (var corner = 0; corner < 8; corner++)
        {
            var (dx, dy, dz) = (corner & 1, corner >> 1 & 1, corner >> 2);
            var (px, py, pz) = (Math.Min(x + dx, DimX - 1), Math.Min(y + dy, DimY - 1), Math.Min(z + dz, DimZ - 1));
            var probe = Index(px, py, pz);
            if (IsHidden(Sight(probe, 0, dx), g.X - px, ref freeX, corner) | IsHidden(Sight(probe, 1, dy), g.Y - py, ref freeY, corner) | IsHidden(Sight(probe, 2, dz), g.Z - pz, ref freeZ, corner))
                hidden |= 1 << corner;
        }
        var walled = hidden << 8;
        for (var pass = 0; pass < 2 && hidden != 0; pass++)
        {
            var nearX = Joined(hidden, 1, 0x55) & freeX;
            var nearY = Joined(hidden, 2, 0x33) & freeY;
            var nearZ = Joined(hidden, 4, 0x0F) & freeZ;
            hidden |= nearX & nearY | nearY & nearZ | nearX & nearZ;
        }
        return hidden | walled;

        static bool IsHidden(int sight, float distance, ref int free, int corner)
        {
            if (sight == NoWall)
            {
                free |= 1 << corner;
                return false;
            }
            return MathF.Abs(distance) * SightSteps > sight + 1e-3f;
        }

        // The corners on the other end of the cell's edges along one axis.
        static int Joined(int corners, int shift, int low) => (corners & low) << shift | corners >> shift & low;
    }
}
