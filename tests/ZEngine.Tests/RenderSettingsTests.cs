using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Values of a hot-reloaded parameter file that would end the window session are kept out of <see cref="RenderSettings"/>.</summary>
public sealed class RenderSettingsTests
{
    private static RenderSettings Applied(string text)
    {
        var settings = new RenderSettings();
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        settings.Apply(file);
        return settings;
    }

    [Theory]
    [InlineData("0", RenderSettings.MinFovDegrees)]
    [InlineData("-30", RenderSettings.MinFovDegrees)]
    [InlineData("180", RenderSettings.MaxFovDegrees)]
    [InlineData("1e9", RenderSettings.MaxFovDegrees)]
    [InlineData("75", 75f)]
    [InlineData("nan", 60f)]
    [InlineData("Infinity", 60f)]
    public void TheFieldOfViewAlwaysGivesAProjection(string written, float expected)
    {
        var settings = Applied($"camera.fov_deg = {written}\n");
        Assert.Equal(expected, settings.FovDegrees);
        // Throws outside (0, π).
        Matrix4x4.CreatePerspectiveFieldOfView(settings.FovDegrees * MathUtil.DegToRad, 16f / 9f, Renderer.NearPlane, 500f);
    }

    [Fact]
    public void NumbersThatAreNotFiniteKeepThePreviousValue()
    {
        var settings = Applied("light.exposure = nan\nfroxel.far = inf\nshadow.max_distance = -inf\nlight.ambient = 0.1 nan 0.1\nfog.density = 0.5\n");
        var defaults = new RenderSettings();
        Assert.Equal(defaults.Exposure, settings.Exposure);
        Assert.Equal(defaults.FroxelFar, settings.FroxelFar);
        Assert.Equal(defaults.ShadowMaxDistance, settings.ShadowMaxDistance);
        Assert.Equal(defaults.Ambient, settings.Ambient);
        Assert.Equal(0.5f, settings.FogDensity);
    }
}
