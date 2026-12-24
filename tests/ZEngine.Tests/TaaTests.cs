using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>CPU mirror of the TAA math (TaaMath: jitter, YCoCg, variance-box clip, blend alpha).</summary>
[Collection(GpuCollection.Name)]
public sealed class TaaTests
{
    private static readonly float[] HaltonBase2 = [1f / 2, 1f / 4, 3f / 4, 1f / 8, 5f / 8, 3f / 8, 7f / 8, 1f / 16, 9f / 16, 5f / 16, 13f / 16, 3f / 16, 11f / 16, 7f / 16, 15f / 16, 1f / 32];

    private static readonly float[] HaltonBase3 = [1f / 3, 2f / 3, 1f / 9, 4f / 9, 7f / 9, 2f / 9, 5f / 9, 8f / 9, 1f / 27, 10f / 27, 19f / 27, 4f / 27, 13f / 27, 22f / 27, 7f / 27, 16f / 27];

    [Fact]
    public void JitterIsTheHaltonSequenceFromIndexOneCenteredAndCyclic()
    {
        for (var k = 0; k < 16; k++)
        {
            var jitter = TaaMath.Jitter((uint)k, 16);
            Assert.Equal(HaltonBase2[k] - 0.5f, jitter.X, 6);
            Assert.Equal(HaltonBase3[k] - 0.5f, jitter.Y, 6);
            Assert.InRange(jitter.X, -0.5f, 0.5f);
            Assert.InRange(jitter.Y, -0.5f, 0.5f);
            Assert.Equal(jitter, TaaMath.Jitter((uint)(k + 16), 16));
        }
        Assert.Equal(TaaMath.Jitter(0, 4), TaaMath.Jitter(4, 4));
    }

    [Fact]
    public void JitterMatrixMovesPointsByThePixelOffset()
    {
        var viewProj = Matrix4x4.CreatePerspectiveFieldOfView(1f, 16f / 9f, 0.05f, 1000f);
        var world = new Vector4(0.3f, -0.2f, -5f, 1f);
        var plain = Vector4.Transform(world, viewProj);
        var moved = Vector4.Transform(world, viewProj * TaaMath.JitterMatrix(new Vector2(0.25f, -0.5f), 1280, 720));
        var dx = (moved.X / moved.W - plain.X / plain.W) * 0.5f * 1280f;
        var dy = -(moved.Y / moved.W - plain.Y / plain.W) * 0.5f * 720f;
        Assert.Equal(0.25f, dx, 3);
        Assert.Equal(-0.5f, dy, 3);
        Assert.Equal(plain.Z / plain.W, moved.Z / moved.W, 6);
    }

    [Theory]
    [InlineData(0f, 0f, 0f)]
    [InlineData(1f, 1f, 1f)]
    [InlineData(0.8f, 0.1f, 0.3f)]
    [InlineData(12f, 0.5f, 3f)]
    public void YCoCgRoundTrips(float r, float g, float b)
    {
        var rgb = new Vector3(r, g, b);
        var back = TaaMath.YCoCgToRgb(TaaMath.RgbToYCoCg(rgb));
        Assert.Equal(rgb.X, back.X, 5);
        Assert.Equal(rgb.Y, back.Y, 5);
        Assert.Equal(rgb.Z, back.Z, 5);
        Assert.Equal(0.25f * r + 0.5f * g + 0.25f * b, TaaMath.RgbToYCoCg(rgb).X, 5);
    }

    [Fact]
    public void ClipKeepsPointsInsideTheBox()
    {
        var center = new Vector3(0.5f, 0f, 0.1f);
        var extent = new Vector3(0.2f, 0.1f, 0.05f);
        var inside = new Vector3(0.6f, -0.05f, 0.12f);
        Assert.Equal(inside, TaaMath.ClipAabb(center, extent, inside));
        Assert.Equal(center, TaaMath.ClipAabb(center, extent, center));
    }

    [Fact]
    public void ClipMovesOutsidePointsOntoTheBoundaryTowardTheCenter()
    {
        var center = new Vector3(0.5f, 0f, 0.1f);
        var extent = new Vector3(0.2f, 0.1f, 0.05f);
        var outside = new Vector3(1.5f, 0.2f, 0.1f);
        var clipped = TaaMath.ClipAabb(center, extent, outside);
        // On the boundary: the largest normalized coordinate is exactly 1.
        var units = Vector3.Abs(clipped - center) / extent;
        Assert.Equal(1f, MathF.Max(units.X, MathF.Max(units.Y, units.Z)), 5);
        // On the segment toward the center (same direction, shorter), not a per-axis clamp.
        var along = Vector3.Normalize(outside - center);
        Assert.Equal(1f, Vector3.Dot(Vector3.Normalize(clipped - center), along), 5);
        Assert.True((clipped - center).Length() < (outside - center).Length());
        var clamped = Vector3.Clamp(outside, center - extent, center + extent);
        Assert.NotEqual(clamped, clipped);
    }

    [Fact]
    public void BlendAlphaStartsWithTheCurrentFrameAndSettlesAtOneMinusFeedback()
    {
        Assert.Equal(1f, TaaMath.BlendAlpha(0.9f, 0));
        Assert.Equal(0.5f, TaaMath.BlendAlpha(0.9f, 1));
        Assert.Equal(0.1f, TaaMath.BlendAlpha(0.9f, 9), 6);
        Assert.Equal(0.1f, TaaMath.BlendAlpha(0.9f, 100), 6);
    }

    /// <summary>
    /// Triangle scene: after the headless TAA convergence the slanted edges have many more in-between (partially covered)
    /// pixels than the aliased render without TAA.
    /// </summary>
    [Fact]
    [Trait("Category", "Gpu")]
    public void ConvergedTaaAntiAliasesTheTriangleEdges()
    {
        const int size = 128;
        var off = Headless.Render(BuiltinScenes.Triangle(), size, size, new RenderSettings());
        var on = Headless.Render(BuiltinScenes.Triangle(), size, size, new RenderSettings { TaaEnabled = true });
        Assert.Equal(0, off.GpuErrors);
        Assert.Equal(0, on.GpuErrors);
        Assert.True(on.TaaActive);
        Assert.Equal(new RenderSettings().TaaConvergeFrames - 1, on.TaaWarmupFrames);

        var clear = Luma(off, 0, 0);
        var inside = int.MaxValue;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var l = Luma(off, x, y);
                if (l > clear + 40)
                    inside = Math.Min(inside, l);
            }
        }
        var offMid = CountBetween(off, clear + 6, inside - 6);
        var onMid = CountBetween(on, clear + 6, inside - 6);
        Assert.True(onMid > offMid * 3 + 40, $"in-between edge pixels: TAA on {onMid}, off {offMid} (luma band {clear + 6}..{inside - 6})");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void TaaRendersAreByteIdentical()
    {
        var settings = new RenderSettings { TaaEnabled = true };
        var first = Headless.Render(BuiltinScenes.ShadowBox(), 96, 64, settings);
        var second = Headless.Render(BuiltinScenes.ShadowBox(), 96, 64, settings);
        Assert.Equal(0, first.GpuErrors);
        Assert.Equal(first.Pixels, second.Pixels);
    }

    private static int Luma(HeadlessResult result, int x, int y)
    {
        var i = (y * result.Width + x) * 4;
        return (result.Pixels[i] * 2126 + result.Pixels[i + 1] * 7152 + result.Pixels[i + 2] * 722) / 10000;
    }

    private static int CountBetween(HeadlessResult result, int low, int high)
    {
        var count = 0;
        for (var y = 0; y < result.Height; y++)
        {
            for (var x = 0; x < result.Width; x++)
            {
                var l = Luma(result, x, y);
                if (l > low && l < high)
                    count++;
            }
        }
        return count;
    }
}
