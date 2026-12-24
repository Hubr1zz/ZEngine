using System.Numerics;
using MathUtil = ZEngine.Core.MathUtil;

namespace ZEngine.Render;

/// <summary>
/// The pressed arcs that cross the grass sheet. They follow from the time alone (no state, so a rerun or a seek shows the
/// same frame), in a world that repeats every 2 x radius; each arc is the copy closest to the camera.
/// </summary>
public static class GrassSheetGusts
{
    /// <summary>
    /// Fills <paramref name="shapes"/> (xy arc center, z half width, w strength) and <paramref name="motions"/> (xy
    /// direction, z thickness, w random phase); <paramref name="camera"/> and the results are xz in the sheet's space.
    /// </summary>
    public static void Evaluate(Vector2 camera, float time, GrassSheetSettings settings, ref GustVectors shapes, ref GustVectors motions)
    {
        var radius = settings.Radius;
        var period = 2f * radius;
        var parameters = settings.Params;
        for (var i = 0; i < settings.GustCount; i++)
        {
            var cycleTime = time / settings.GustLifetime + Hash(i, 0, 0);
            var cycle = (int)MathF.Floor(cycleTime);
            var phase = cycleTime - cycle;
            var (sin, cos) = MathF.SinCos((Hash(i, cycle, 1) * 2f - 1f) * settings.GustSpreadDegrees * MathUtil.DegToRad);
            var direction = new Vector2(parameters.WindX * cos - parameters.WindZ * sin, parameters.WindX * sin + parameters.WindZ * cos);
            var travelled = new Vector2(Hash(i, cycle, 2), Hash(i, cycle, 3)) * period + direction * (parameters.WindSpeed * phase * settings.GustLifetime);
            var offset = new Vector2(Repeat(travelled.X - camera.X + radius, period), Repeat(travelled.Y - camera.Y + radius, period)) - new Vector2(radius);
            var center = camera + offset;

            // Spreads while it travels; fades in, out, and near the edge of the field, where it changes to another copy.
            var halfWidth = 0.5f * settings.GustWidth * float.Lerp(0.7f, 1.3f, Hash(i, cycle, 4)) * float.Lerp(0.6f, 1f, phase);
            var edge = MathF.Max(MathF.Abs(offset.X), MathF.Abs(offset.Y)) / radius;
            var strength = SmoothStep(phase / 0.2f) * (1f - SmoothStep((phase - 0.7f) / 0.3f)) * (1f - SmoothStep((edge - 0.8f) / 0.2f)) * float.Lerp(0.65f, 1f, Hash(i, cycle, 5));
            var variation = settings.GustThicknessVariation;
            var thickness = settings.GustThickness * float.Lerp(1f - variation, 1f + variation, Hash(i, cycle, 7));
            shapes[i] = new Vector4(center, halfWidth, strength);
            motions[i] = new Vector4(direction, thickness, Hash(i, cycle, 6) * 100f);
        }
    }

    private static float Repeat(float value, float length) => value - MathF.Floor(value / length) * length;

    internal static float SmoothStep(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    // Integer hash (a PCG variant), 0..1.
    private static float Hash(int a, int b, int c)
    {
        unchecked
        {
            var state = (uint)a * 747796405u + (uint)b * 2891336453u + (uint)c * 277803737u + 2891336453u;
            var word = ((state >> (int)((state >> 28) + 4u)) ^ state) * 277803737u;
            word = (word >> 22) ^ word;
            return (word >> 8) * (1f / 16777216f);
        }
    }
}
