using System.Numerics;
using System.Runtime.CompilerServices;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>The outline.* parameters: off by default, one set for plants and one for the rest, parsed and clamped.</summary>
public sealed class OutlineTests
{
    [Fact]
    public void IsOffByDefault()
    {
        var outline = new RenderSettings().Outline;
        Assert.Equal(0f, outline.Building.Strength);
        Assert.Equal(0f, outline.Foliage.Strength);
        // The layout of outline.wgsl.
        Assert.Equal(96, Unsafe.SizeOf<OutlineUniforms>());
    }

    [Fact]
    public void PlantsAndBuildingsAreSetApart()
    {
        var outline = Apply("outline.building.strength = 1\noutline.building.threshold = 0.02\noutline.building.color_max = 0.2 0.1 0\noutline.foliage.strength = 0.4\noutline.foliage.fade_curve = 2\n");
        Assert.Equal((1f, 0.02f, 1f, new Vector3(0.2f, 0.1f, 0f)), (outline.Building.Strength, outline.Building.Threshold, outline.Building.FadeCurve, outline.Building.ColorMax));
        Assert.Equal((0.4f, 0.006f, 2f, Vector3.Zero), (outline.Foliage.Strength, outline.Foliage.Threshold, outline.Foliage.FadeCurve, outline.Foliage.ColorMax));
    }

    [Fact]
    public void ValuesAreClampedAndUpperBoundsStayAboveLowerOnes()
    {
        var building = Apply("outline.building.strength = 3\noutline.building.threshold = 0.5\noutline.building.fade_near = 30\noutline.building.fade_far = 5\noutline.building.fade_curve = nan\noutline.building.color_min = -1 0.5 nan\noutline.building.color_max = 2 0.5 -1\n").Building;
        Assert.Equal(1f, building.Strength);
        Assert.True(building.ThresholdFull > building.Threshold);
        Assert.True(building.FadeFar > building.FadeNear);
        Assert.Equal(1f, building.FadeCurve);
        Assert.Equal(Vector3.Zero, building.ColorMin);
        Assert.Equal(new Vector3(1f, 0.5f, 0f), building.ColorMax);
    }

    private static OutlineSettings Apply(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        var settings = new RenderSettings();
        settings.Apply(file, new StringWriter());
        return settings.Outline;
    }
}
