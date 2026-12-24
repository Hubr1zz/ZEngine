using System.Numerics;

namespace ZEngine.Render;

/// <summary>CPU mirrors of the TAA math (taa_resolve.wgsl): projection jitter, YCoCg, variance-box clip, blend alpha.</summary>
public static class TaaMath
{
    /// <summary>
    /// Projection jitter of TAA frame <paramref name="frameIndex"/> in pixels, in [-0.5, 0.5)²: Halton(2, 3) point
    /// (frameIndex mod <paramref name="samples"/>) + 1 (index 0 of the sequence is the origin and is skipped).
    /// </summary>
    public static Vector2 Jitter(uint frameIndex, int samples)
    {
        var index = (int)(frameIndex % (uint)Math.Max(samples, 1)) + 1;
        return new Vector2(FroxelResources.Halton(index, 2) - 0.5f, FroxelResources.Halton(index, 3) - 0.5f);
    }

    /// <summary>
    /// Clip-space translation that moves every point <paramref name="jitter"/> pixels on a
    /// <paramref name="width"/> x <paramref name="height"/> target (pixel y points down, NDC y up).
    /// </summary>
    public static Matrix4x4 JitterMatrix(Vector2 jitter, int width, int height) => Matrix4x4.CreateTranslation(2f * jitter.X / width, -2f * jitter.Y / height, 0f);

    public static Vector3 RgbToYCoCg(Vector3 c) => new(0.25f * c.X + 0.5f * c.Y + 0.25f * c.Z, 0.5f * c.X - 0.5f * c.Z, -0.25f * c.X + 0.5f * c.Y - 0.25f * c.Z);

    public static Vector3 YCoCgToRgb(Vector3 c)
    {
        var t = c.X - c.Z;
        return new Vector3(t + c.Y, c.X + c.Z, t - c.Y);
    }

    /// <summary>
    /// Moves <paramref name="point"/> toward <paramref name="center"/> along the line between them until it lies inside the
    /// box center ± <paramref name="extent"/> (Salvi 2016 clip, not a per-axis clamp); points inside stay unchanged.
    /// </summary>
    public static Vector3 ClipAabb(Vector3 center, Vector3 extent, Vector3 point)
    {
        var v = point - center;
        var units = Vector3.Abs(v) / Vector3.Max(extent, new Vector3(1e-6f));
        var m = MathF.Max(units.X, MathF.Max(units.Y, units.Z));
        if (m <= 1f)
            return point;
        return center + v / m;
    }

    /// <summary>Share of the current frame: max(1 - feedback, 1 / (n + 1)) with n valid history frames.</summary>
    public static float BlendAlpha(float feedback, int historyFrames) => MathF.Max(1f - feedback, 1f / (historyFrames + 1));

    /// <summary>D23 reactive weight: the current frame's alpha above 1 (particles) pulls the blend alpha toward 1.</summary>
    public static float ReactiveAlpha(float alpha, float currentAlpha) => alpha + (1f - alpha) * Math.Clamp(currentAlpha - 1f, 0f, 1f);
}
