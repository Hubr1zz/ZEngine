using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// CPU reference of water_sim.wgsl (virtual pipe method, S5 7.2) for tests: one step updates the four outflows of every
/// cell from the surface differences (bed + mover displacement + depth), limits them to the water the cell holds, then
/// moves the water. Closed walls at the patch edge; the total volume is conserved up to float rounding.
/// </summary>
public static class WaterMath
{
    public const float Gravity = 9.81f;

    /// <summary>Height of the movers inside the water column between bed <paramref name="b"/> and surface b + d (water_common.wgsl occupancy).</summary>
    public static float Occupancy(Vector2 xz, float b, float d, ReadOnlySpan<Vector4> movers)
    {
        var occ = 0f;
        foreach (var mover in movers)
        {
            var rho2 = Vector2.DistanceSquared(xz, new Vector2(mover.X, mover.Z));
            var r2 = mover.W * mover.W;
            if (rho2 >= r2)
                continue;
            var half = MathF.Sqrt(r2 - rho2);
            occ += MathF.Max(MathF.Min(mover.Y + half, b + d) - MathF.Max(mover.Y - half, b), 0f);
        }
        return occ;
    }

    /// <summary>One simulation step in place (<paramref name="flux"/> = outflow to -x, +x, -z, +z per cell).</summary>
    public static void Step(WaterPatch patch, float[] depth, Vector4[] flux, float dt, float damping, ReadOnlySpan<Vector4> movers)
    {
        var n = patch.Resolution;
        var cell = patch.CellSize;
        var bed = patch.Bed;
        var surface = new float[n * n];
        for (var j = 0; j < n; j++)
        {
            for (var i = 0; i < n; i++)
            {
                var k = j * n + i;
                surface[k] = bed[k] + depth[k] + Occupancy(patch.CellCenter(i, j), bed[k], depth[k], movers);
            }
        }
        var a = dt * Gravity * cell;
        for (var j = 0; j < n; j++)
        {
            for (var i = 0; i < n; i++)
            {
                var k = j * n + i;
                var h = surface[k];
                var old = flux[k] * damping;
                var f = Vector4.Zero;
                if (i > 0)
                    f.X = MathF.Max(old.X + a * (h - surface[k - 1]), 0f);
                if (i + 1 < n)
                    f.Y = MathF.Max(old.Y + a * (h - surface[k + 1]), 0f);
                if (j > 0)
                    f.Z = MathF.Max(old.Z + a * (h - surface[k - n]), 0f);
                if (j + 1 < n)
                    f.W = MathF.Max(old.W + a * (h - surface[k + n]), 0f);
                var total = f.X + f.Y + f.Z + f.W;
                if (total > 0f)
                    f *= MathF.Min(depth[k] * cell * cell / (total * dt), 1f);
                flux[k] = f;
            }
        }
        for (var j = 0; j < n; j++)
        {
            for (var i = 0; i < n; i++)
            {
                var k = j * n + i;
                var inflow = 0f;
                if (i > 0)
                    inflow += flux[k - 1].Y;
                if (i + 1 < n)
                    inflow += flux[k + 1].X;
                if (j > 0)
                    inflow += flux[k - n].W;
                if (j + 1 < n)
                    inflow += flux[k + n].Z;
                var f = flux[k];
                depth[k] = MathF.Max(depth[k] + dt * (inflow - (f.X + f.Y + f.Z + f.W)) / (cell * cell), 0f);
            }
        }
    }
}
