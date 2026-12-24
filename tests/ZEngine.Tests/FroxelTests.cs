using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>CPU mirror of the froxel math (FroxelMath), the froxel jitter / cut rules and the present tone maps.</summary>
public sealed class FroxelTests
{
    [Theory]
    [InlineData(0.3f)]
    [InlineData(1f)]
    [InlineData(7.5f)]
    [InlineData(42f)]
    [InlineData(80f)]
    public void SliceDistributionRoundTrips(float distance)
    {
        var slice = FroxelMath.DistanceSlice(distance, 128, 0.3f, 80f);
        Assert.Equal(distance, FroxelMath.SliceDistance(slice, 128, 0.3f, 80f), distance * 1e-4f);
        Assert.Equal(0f, FroxelMath.DistanceSlice(0.3f, 128, 0.3f, 80f), 4);
        Assert.Equal(128f, FroxelMath.DistanceSlice(80f, 128, 0.3f, 80f), 3);
    }

    /// <summary>Uniform medium with constant in-scattered radiance L: integral = L (1 − e^(−σ d)) / σ over d = far − near.</summary>
    [Theory]
    [InlineData(0.02f, 1f)]
    [InlineData(0.3f, 0.5f)]
    [InlineData(1e-6f, 2f)]
    public void UniformMediumMatchesTheAnalyticIntegral(float sigma, float radiance)
    {
        const int slices = 128;
        const float near = 0.3f;
        const float far = 80f;
        var scatter = new Vector3[slices];
        var extinction = new float[slices];
        Array.Fill(scatter, new Vector3(sigma * radiance));
        Array.Fill(extinction, sigma);
        var inscatter = new Vector3[slices];
        var transmittance = new float[slices];
        FroxelMath.Integrate(scatter, extinction, near, far, inscatter, transmittance);
        for (var k = 0; k < slices; k += 9)
        {
            var d = FroxelMath.SliceDistance(k + 1, slices, near, far) - near;
            var expected = radiance * (1f - MathF.Exp(-sigma * d));
            Assert.InRange(inscatter[k].X, expected * 0.99f - 1e-7f, expected * 1.01f + 1e-7f);
            Assert.Equal(MathF.Exp(-sigma * d), transmittance[k], 4);
        }
    }

    [Fact]
    public void FogCapKeepsTransmittanceAboveOneMinusMax()
    {
        var (s, t) = FroxelMath.Cap(new Vector3(0.6f), 0.1f, 0.5f);
        Assert.Equal(0.5f, t, 6);
        Assert.Equal(0.6f * 0.5f / 0.9f, s.X, 5);
        var (thin, thinT) = FroxelMath.Cap(new Vector3(0.05f), 0.9f, 0.85f);
        Assert.Equal(0.9f, thinT, 6);
        Assert.Equal(0.05f, thin.X, 6);
    }

    [Fact]
    public void JitterIsHaltonInTheUnitCubeAroundZero()
    {
        Assert.Equal(new Vector3(0f, 1f / 3f - 0.5f, 0.2f - 0.5f), FroxelResources.Jitter(1));
        for (var i = 1; i <= 64; i++)
        {
            var j = FroxelResources.Jitter(i);
            Assert.InRange(j.X, -0.5f, 0.5f);
            Assert.InRange(j.Y, -0.5f, 0.5f);
            Assert.InRange(j.Z, -0.5f, 0.5f);
        }
    }

    [Fact]
    public void CameraCutsAreJumpsOrLargeTurns()
    {
        var a = new CameraPose(Vector3.Zero, 0f, 0f);
        Assert.False(FroxelResources.IsCut(a, a with { Position = new Vector3(0.5f, 0f, 0f) }, 2f));
        Assert.True(FroxelResources.IsCut(a, a with { Position = new Vector3(3f, 0f, 0f) }, 2f));
        Assert.False(FroxelResources.IsCut(a, a with { Yaw = 0.3f }, 2f));
        Assert.True(FroxelResources.IsCut(a, a with { Yaw = 0.6f }, 2f));
        Assert.False(FroxelResources.IsCut(a with { Yaw = 3.1f }, a with { Yaw = -3.1f }, 2f));
    }

    [Fact]
    public void ShoulderToneMapIsIdentityBelowTheShoulderMonotonicAndBoundedByOne()
    {
        const float s = 0.8f;
        foreach (var c in new[] { 0f, 0.1f, 0.5f, 0.79f, 0.8f })
            Assert.Equal(c, ColorMath.Shoulder(c, s));
        var previous = 0f;
        for (var c = 0f; c < 50f; c += 0.01f)
        {
            var v = ColorMath.Shoulder(c, s);
            Assert.True(v >= previous, $"not monotonic at {c}");
            Assert.True(v <= 1f, $"above 1 at {c}");
            Assert.True(v < 1f || c > 3f, $"reached 1 too early at {c}");
            previous = v;
        }
        Assert.InRange(ColorMath.Shoulder(1000f, s), 0.9999f, 1f);
        Assert.Equal(0.8f + 0.2f * (1f - MathF.Exp(-1f)), ColorMath.Shoulder(1f, s), 6);
    }

    [Fact]
    public void EffectiveTileKeepsTheGridWithinTheVolumeLimits()
    {
        var tile = FroxelResources.EffectiveTilePx(3840, 2160, 2, 512);
        var gridX = (3840 + tile - 1) / tile;
        var gridY = (2160 + tile - 1) / tile;
        Assert.True(gridX <= FroxelResources.MaxGridDimension && gridY <= FroxelResources.MaxGridDimension, $"{gridX}x{gridY}");
        Assert.True((long)gridX * gridY * 512 <= FroxelResources.MaxFroxels, $"{gridX}x{gridY}x512");
        // The smallest such tile: one pixel less no longer fits.
        Assert.True((long)((3840 + tile - 2) / (tile - 1)) * ((2160 + tile - 2) / (tile - 1)) * 512 > FroxelResources.MaxFroxels);
        Assert.Equal(8, FroxelResources.EffectiveTilePx(1920, 1080, 8, 128));
    }
}
