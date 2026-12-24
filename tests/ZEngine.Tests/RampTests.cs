using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Continuous style controls (spec §13): soft stair, edge-softness scale, volumetric component stepping, disc samples.</summary>
public sealed class RampTests
{
    private static readonly string[] StyleKeys = ["shadow.edge_softness", "vol.edge_softness", "palette.stepping", "palette.steps", "vol.sun_stepping", "vol.sun_steps", "vol.lamp_stepping", "vol.lamp_steps"];

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void SoftStairWithoutSteppingIsTheIdentity(int levels)
    {
        for (var i = 0; i <= 1000; i++)
        {
            var x = i / 1000f;
            Assert.Equal(x, RampMath.SoftStair(x, levels, 0f), 5);
        }
    }

    /// <summary>Below full stepping the stair is continuous: neighbouring samples differ by at most the steepest slope (1.5 / (1 − s)) times the spacing.</summary>
    [Theory]
    [InlineData(0.25f)]
    [InlineData(0.5f)]
    [InlineData(0.9f)]
    [InlineData(0.98f)]
    public void SoftStairBelowFullSteppingIsContinuous(float stepping)
    {
        const int samples = 100000;
        const float dx = 1f / samples;
        var bound = 1.5f / (1f - stepping) * dx * 1.01f + 1e-5f;
        foreach (var levels in new[] { 2, 3, 4, 7 })
        {
            var previous = RampMath.SoftStair(0f, levels, stepping);
            for (var i = 1; i <= samples; i++)
            {
                var value = RampMath.SoftStair(i * dx, levels, stepping);
                Assert.True(MathF.Abs(value - previous) <= bound, $"jump {value - previous} at x {i * dx} (n {levels}, s {stepping}, bound {bound})");
                previous = value;
            }
            Assert.Equal(1f, previous, 5);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(6)]
    public void SoftStairAtFullSteppingRoundsToTheLevels(int levels)
    {
        var n = levels - 1;
        for (var i = 0; i <= 1000; i++)
        {
            var x = i / 1000f;
            var fraction = x * n - MathF.Floor(x * n);
            if (MathF.Abs(fraction - 0.5f) < 2e-3f)
                continue;
            Assert.Equal(MathF.Round(x * n, MidpointRounding.AwayFromZero) / n, RampMath.SoftStair(x, levels, 1f), 5);
        }
    }

    [Fact]
    public void EdgeSoftnessScaleIsMonotonicWithThePhysicalAngleAtOneHalf()
    {
        Assert.Equal(0f, RampMath.EdgeSoftnessScale(0f));
        Assert.Equal(1f, RampMath.EdgeSoftnessScale(0.5f), 6);
        Assert.Equal(4f, RampMath.EdgeSoftnessScale(1f), 6);
        var previous = -1f;
        for (var i = 0; i <= 100; i++)
        {
            var k = RampMath.EdgeSoftnessScale(i / 100f);
            Assert.True(k > previous, $"k({i / 100f}) = {k} is not above {previous}");
            previous = k;
        }
        Assert.Equal(2f * MathF.Tan(0.5f * MathUtil.DegToRad), RampMath.PenumbraTan(1f, 0.5f), 6);
        Assert.Equal(0f, RampMath.PenumbraTan(1f, 0f));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.01f)]
    [InlineData(0.7f)]
    [InlineData(3f)]
    [InlineData(40f)]
    public void ComponentSteppingAtZeroKeepsTheInscatter(float inscatter)
    {
        var (position, value) = RampMath.StepComponent(inscatter, 1.5f, 3, 0f);
        Assert.Equal(inscatter, value);
        Assert.Equal(1f - MathF.Exp(-inscatter * 1.5f), position, 6);
        Assert.Equal(inscatter, RampMath.StepComponent(inscatter, 1.5f, 0, 1f).Inscatter);
    }

    [Fact]
    public void ComponentSteppingMapsBackThroughTheSteppedPosition()
    {
        var (position, value) = RampMath.StepComponent(0.4f, 1f, 3, 1f);
        Assert.Equal(0.5f, position, 5);
        Assert.Equal(-MathF.Log(0.5f), value, 5);
        var (top, topValue) = RampMath.StepComponent(100f, 1f, 3, 1f);
        Assert.Equal(1f, top, 5);
        Assert.Equal(-MathF.Log(1f - RampMath.MaxStepPosition), topValue, 3);
    }

    [Fact]
    public void DiscPointsAreDistinctAndInsideTheUnitDisc()
    {
        var points = Enumerable.Range(1, RampMath.DiscPeriod).Select(RampMath.Disc).ToArray();
        Assert.All(points, point => Assert.True(point.Length() <= 1f + 1e-6f));
        Assert.Equal(RampMath.DiscPeriod, points.Distinct().Count());
        Assert.Equal(RampMath.Disc(1), RampMath.Disc(1 + RampMath.DiscPeriod));
    }

    [Fact]
    public void StyleKeysParseWithRanges()
    {
        Assert.True(ParamFile.TryParse("palette.steps = 1\nvol.sun_steps = 4.4\nvol.lamp_steps = 999\npalette.stepping = 2\nshadow.edge_softness = -1\n", out var file, out var error), error);
        var settings = new RenderSettings();
        settings.Apply(file);
        Assert.Equal(0, settings.PaletteSteps);
        Assert.Equal(4, settings.VolSunSteps);
        Assert.Equal(RenderSettings.MaxSteps, settings.VolLampSteps);
        Assert.Equal(1f, settings.PaletteStepping);
        Assert.Equal(0f, settings.ShadowEdgeSoftness);
    }

    [Theory]
    [InlineData("a2_shaft.params")]
    [InlineData("testbed.params")]
    public void ParamsFilesWriteEveryStyleKey(string name)
    {
        var file = ParamFile.Load(Path.Combine(RepoRoot(), "testbed", "assets", name));
        foreach (var key in StyleKeys)
            Assert.True(file.TryGetString(key, out _), $"{name} lacks {key}");
    }

    private static string RepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ZEngine.slnx")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("repository root (ZEngine.slnx) not found");
    }
}
