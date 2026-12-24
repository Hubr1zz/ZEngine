using ZEngine.Render;

namespace ZEngine.Tests;

public sealed class FogTests
{
    [Fact]
    public void ExtinctionIsUniformDensityPlusTheHeightLayer()
    {
        Assert.Equal(0.02f + 0.05f, FogMath.Extinction(0f, 0.02f, 0.05f, 0f, 0.2f), 6);
        Assert.Equal(0.02f + 0.05f * MathF.Exp(-1f), FogMath.Extinction(5f, 0.02f, 0.05f, 0f, 0.2f), 6);
        Assert.Equal(0.02f + 0.05f * MathF.Exp(30f), FogMath.Extinction(-1000f, 0.02f, 0.05f, 0f, 0.2f), 0);
    }

    /// <summary>Henyey-Greenstein integrates to 1 over the sphere: 2π ∫ p(μ) dμ over μ in [-1, 1].</summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(0.5f)]
    [InlineData(-0.3f)]
    [InlineData(0.8f)]
    public void HenyeyGreensteinIntegratesToOne(float g)
    {
        const int steps = 20000;
        var sum = 0.0;
        for (var i = 0; i < steps; i++)
        {
            var mu = -1.0 + (i + 0.5) * 2.0 / steps;
            sum += FogMath.HenyeyGreenstein((float)mu, g) * 2.0 / steps;
        }
        Assert.InRange(2.0 * Math.PI * sum, 0.995, 1.005);
    }

    [Fact]
    public void TwoLobePhaseBlendsTheLobes()
    {
        Assert.Equal(FogMath.HenyeyGreenstein(0.3f, 0.6f), FogMath.TwoLobePhase(0.3f, 0.6f, -0.2f, 1f), 6);
        Assert.Equal(FogMath.HenyeyGreenstein(0.3f, -0.2f), FogMath.TwoLobePhase(0.3f, 0.6f, -0.2f, 0f), 6);
    }

    /// <summary>Closed-form louver average against a 20000-step midpoint integration of the box wave.</summary>
    [Theory]
    [InlineData(0.3f, 5.7f, 32f, 19.2f)]
    [InlineData(-40f, 75f, 32f, 19.2f)]
    [InlineData(1000.5f, 1001f, 32f, 12f)]
    [InlineData(10f, -90f, 16f, 8f)]
    [InlineData(5f, 300f, 32f, 0f)]
    [InlineData(-7f, 70f, 32f, 32f)]
    public void LouverAverageMatchesNumericIntegration(float a, float b, float period, float open)
    {
        const int steps = 20000;
        var lo = Math.Min(a, b);
        var width = Math.Abs(b - a);
        var numeric = 0.0;
        for (var i = 0; i < steps; i++)
        {
            var y = lo + (i + 0.5) * width / steps;
            var phase = y - Math.Floor(y / period) * period;
            numeric += phase < open ? 1.0 : 0.0;
        }
        numeric /= steps;
        Assert.InRange(FogMath.LouverAverage(a, b, period, open), numeric - 2e-3, numeric + 2e-3);
    }

    [Fact]
    public void LouverAverageOfATinyIntervalIsAPointSample()
    {
        Assert.Equal(1f, FogMath.LouverAverage(3f, 3f, 32f, 19.2f));
        Assert.Equal(0f, FogMath.LouverAverage(25f, 25.0001f, 32f, 19.2f));
        Assert.Equal(1f, FogMath.LouverAverage(-30f, -30f, 32f, 19.2f));
    }
}
