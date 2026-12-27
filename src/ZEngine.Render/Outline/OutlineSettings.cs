using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>
/// outline.*: one pixel wide lines where the depth jumps (outline.wgsl), with one set of values for plants
/// (outline.foliage.*: cards, grass and materials with outline = foliage), one for props (outline.decor.*: materials with
/// outline = decor) and one for everything else (outline.building.*).
/// On by default; strength = 0 turns a group off.
/// </summary>
public sealed class OutlineSettings
{
    public OutlineStyle Building { get; } = new();

    /// <summary>Fainter, only near and only at larger jumps: every leaf edge is a jump, full lines would turn plants black.</summary>
    public OutlineStyle Foliage { get; } = new() { Strength = 0.35f, Threshold = 0.04f, ThresholdFull = 0.15f, FadeNear = 3f, FadeFar = 12f };

    public OutlineStyle Decor { get; } = new();

    public void Apply(ParamFile file)
    {
        Building.Apply(file, "outline.building.");
        Foliage.Apply(file, "outline.foliage.");
        Decor.Apply(file, "outline.decor.");
    }
}

/// <summary>Which values of <see cref="OutlineSettings"/> draw the lines of a material (.materials <c>outline</c>).</summary>
public enum OutlineGroup
{
    Building,
    Foliage,
    Decor,
}

/// <summary>The lines of one group of surfaces (<see cref="OutlineSettings"/>).</summary>
public sealed class OutlineStyle
{
    /// <summary>strength: opacity of the line, 0..1; 0 = off. A line cannot be thinner than a pixel, a lower strength makes it look so.</summary>
    public float Strength { get; internal set; } = 1f;

    /// <summary>threshold / threshold_full: depth jump, relative to the distance, at which a line starts and at which it is full.</summary>
    public float Threshold { get; internal set; } = 0.006f;

    public float ThresholdFull { get; internal set; } = 0.012f;

    /// <summary>fade_near / fade_far: camera distance (m) at which the lines start to fade and are gone, on top of the fog.</summary>
    public float FadeNear { get; internal set; } = 15f;

    public float FadeFar { get; internal set; } = 40f;

    /// <summary>fade_curve: exponent of the fade; 1 = even, above 1 most of it goes close to fade_near, below 1 close to fade_far.</summary>
    public float FadeCurve { get; private set; } = 1f;

    /// <summary>color_min / color_max (0..1 as in a color picker): color of the line on a black and on a white surface; in between it follows the surface's lightness.</summary>
    public Vector3 ColorMin { get; private set; }

    public Vector3 ColorMax { get; private set; }

    internal void Apply(ParamFile file, string prefix)
    {
        Strength = Number(file, prefix + "strength", Strength, 0f, 1f);
        Threshold = Number(file, prefix + "threshold", Threshold, 0.0001f, 10f);
        ThresholdFull = Number(file, prefix + "threshold_full", ThresholdFull, Threshold * 1.001f, 11f);
        FadeNear = Number(file, prefix + "fade_near", FadeNear, 0f, 10000f);
        FadeFar = Number(file, prefix + "fade_far", FadeFar, FadeNear + 0.01f, 10001f);
        FadeCurve = Number(file, prefix + "fade_curve", FadeCurve, 0.05f, 20f);
        ColorMin = Color(file, prefix + "color_min", ColorMin);
        ColorMax = Color(file, prefix + "color_max", ColorMax);
    }

    private static Vector3 Color(ParamFile file, string key, Vector3 fallback)
    {
        var value = file.GetVec3(key, fallback);
        return float.IsFinite(value.X + value.Y + value.Z) ? Vector3.Clamp(value, Vector3.Zero, Vector3.One) : fallback;
    }

    private static float Number(ParamFile file, string key, float fallback, float min, float max)
    {
        var value = file.GetFloat(key, fallback);
        return Math.Clamp(float.IsFinite(value) ? value : fallback, min, max);
    }
}
