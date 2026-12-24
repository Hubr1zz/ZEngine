using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>hatch.*: pen strokes on materials with hatch = 1 (<see cref="MaterialsFile"/>, hatch.wgsl): groups of short lines along the surface, more of them in the dark side and the penumbra.</summary>
public sealed class HatchSettings
{
    /// <summary>hatch.strength: opacity of a line at full coverage; 0 = no lines.</summary>
    public float Strength { get; set; } = 0.85f;

    /// <summary>hatch.spacing_px: line distance aimed for on screen.</summary>
    public float SpacingPx { get; set; } = 7f;

    /// <summary>hatch.width_px: line width on screen.</summary>
    public float WidthPx { get; set; } = 1.3f;

    /// <summary>hatch.base_spacing: line distance in meters of the finest level (on meshes with 2 m per texture repeat); it doubles per octave of distance.</summary>
    public float BaseSpacing { get; set; } = 0.008f;

    /// <summary>hatch.lines_min: fewest lines of a group.</summary>
    public float LinesMin { get; set; } = 5f;

    /// <summary>hatch.lines_max: most lines of a group.</summary>
    public float LinesMax { get; set; } = 12f;

    /// <summary>hatch.stroke_length: length of the longest lines in line distances.</summary>
    public float StrokeLength { get; set; } = 26f;

    /// <summary>hatch.length_random: how much the lengths differ, between groups and between the lines of one; 0 = all alike.</summary>
    public float LengthRandom { get; set; } = 0.7f;

    /// <summary>hatch.long_share: share of the columns of groups along the surface that have long groups.</summary>
    public float LongShare { get; set; } = 0.8f;

    /// <summary>hatch.long_length: length of the long groups as a multiple of hatch.stroke_length.</summary>
    public float LongLength { get; set; } = 4f;

    /// <summary>hatch.light_cut: how much every place decides for itself whether it gets the lines of a long group; 0 = the middle of the group decides for all of it (if it is not further than 128 pixels away).</summary>
    public float LightCut { get; set; } = 1f;

    /// <summary>hatch.spacing_random: how much the line distances differ, between groups and inside one.</summary>
    public float SpacingRandom { get; set; } = 0.6f;

    /// <summary>hatch.group_density: how close the groups stand; 1 = next to each other, 0.25 = a quarter as many.</summary>
    public float GroupDensity { get; set; } = 0.8f;

    /// <summary>hatch.scatter: degrees a group may turn away from its direction (texture up, or the crossing direction).</summary>
    public float Scatter { get; set; } = 3f;

    /// <summary>hatch.bend: how far the lines of a group bend, in line distances.</summary>
    public float Bend { get; set; } = 0.5f;

    /// <summary>hatch.cross: density above which groups in a crossing direction join.</summary>
    public float Cross { get; set; } = 0.55f;

    /// <summary>hatch.cross_angle: direction of the crossing groups in degrees from the horizontal of the texture; the others lie at 180 - this.</summary>
    public float CrossAngle { get; set; } = 30f;

    /// <summary>hatch.cross_share: share of the crossing groups that exist at all.</summary>
    public float CrossShare { get; set; } = 0.6f;

    /// <summary>hatch.cross_length: how long crossing lines are, 1 = as long as hatch.stroke_length.</summary>
    public float CrossLength { get; set; } = 0.5f;

    /// <summary>hatch.break_width: near lines finer than this (pixels) break up into dashes, the finer the shorter, and keep their width; it shrinks to 0 at hatch.fade_far; 0 = never.</summary>
    public float BreakWidth { get; set; }

    /// <summary>hatch.cross_width: how wide crossing lines are, 1 = as wide as the others.</summary>
    public float CrossWidth { get; set; } = 0.7f;

    /// <summary>hatch.tone_dark: 受光位置 of full density.</summary>
    public float ToneDark { get; set; } = 0.1f;

    /// <summary>hatch.tone_light: 受光位置 of the first groups.</summary>
    public float ToneLight { get; set; } = 0.55f;

    /// <summary>hatch.grain: density in full light, a few groups that give the material texture; 0 = lit surfaces stay blank.</summary>
    public float Grain { get; set; }

    /// <summary>hatch.patch: how much a slow noise on the surface takes whole groups out.</summary>
    public float Patch { get; set; } = 1f;

    /// <summary>hatch.crease: how many lines nooks get on top: under ledges, in corners, next to rubble.</summary>
    public float Crease { get; set; } = 0.6f;

    /// <summary>hatch.reach: how far (m) hatch.crease looks for something in front of the surface.</summary>
    public float Reach { get; set; } = 1.5f;

    /// <summary>hatch.form: how much sides turned to the main light and the sky lose lines, also where all sides lie in shadow.</summary>
    public float Form { get; set; } = 0.6f;

    /// <summary>hatch.stain: how many lines streaks and grime on walls get on top.</summary>
    public float Stain { get; set; } = 0.3f;

    /// <summary>hatch.pale_lines: how many of their lines pale surfaces lose, 1 = all.</summary>
    public float PaleLines { get; set; } = 0.5f;

    /// <summary>hatch.pale_ink: how much fainter the lines on pale surfaces are, 1 = gone.</summary>
    public float PaleInk { get; set; } = 0.4f;

    /// <summary>hatch.pale_start: lightness (OKLab, 0..1) of the color of a surface from which it counts as pale.</summary>
    public float PaleStart { get; set; } = 0.5f;

    /// <summary>hatch.pale_end: lightness from which hatch.pale_lines and hatch.pale_ink act in full.</summary>
    public float PaleEnd { get; set; } = 0.85f;

    /// <summary>hatch.graze_start: angle in degrees between the view and the surface normal from which a surface seen from the side loses groups.</summary>
    public float GrazeStart { get; set; } = 60f;

    /// <summary>hatch.graze_end: angle from which it has none.</summary>
    public float GrazeEnd { get; set; } = 80f;

    /// <summary>hatch.fade_near: camera distance (m) from which the lines become fainter, thinner and finer.</summary>
    public float FadeNear { get; set; } = 8f;

    /// <summary>hatch.fade_far: camera distance (m) at which they are gone.</summary>
    public float FadeFar { get; set; } = 20f;

    /// <summary>hatch.fade_curve: how they go between the two: 1 = evenly, larger = most of it soon after hatch.fade_near.</summary>
    public float FadeCurve { get; set; } = 1f;

    /// <summary>hatch.far_width: line width near hatch.fade_far as a share of hatch.width_px.</summary>
    public float FarWidth { get; set; } = 0.5f;

    /// <summary>hatch.far_spacing: line distance near hatch.fade_far as a share of hatch.spacing_px; the groups shrink with it.</summary>
    public float FarSpacing { get; set; } = 0.7f;

    public void Apply(ParamFile file)
    {
        Strength = Number(file, "hatch.strength", Strength, 0f, 1f);
        SpacingPx = Number(file, "hatch.spacing_px", SpacingPx, 2f, 200f);
        WidthPx = Number(file, "hatch.width_px", WidthPx, 0.1f, 50f);
        BaseSpacing = Number(file, "hatch.base_spacing", BaseSpacing, 0.0005f, 10f);
        LinesMin = Number(file, "hatch.lines_min", LinesMin, 1f, 60f);
        LinesMax = Number(file, "hatch.lines_max", LinesMax, LinesMin, 60f);
        StrokeLength = Number(file, "hatch.stroke_length", StrokeLength, 2f, 100f);
        LengthRandom = Number(file, "hatch.length_random", LengthRandom, 0f, 1f);
        LongShare = Number(file, "hatch.long_share", LongShare, 0f, 1f);
        LongLength = Number(file, "hatch.long_length", LongLength, 1f, 10f);
        LightCut = Number(file, "hatch.light_cut", LightCut, 0f, 1f);
        SpacingRandom = Number(file, "hatch.spacing_random", SpacingRandom, 0f, 1f);
        GroupDensity = Number(file, "hatch.group_density", GroupDensity, 0.05f, 1f);
        Scatter = Number(file, "hatch.scatter", Scatter, 0f, 25f);
        Bend = Number(file, "hatch.bend", Bend, 0f, 4f);
        Cross = Number(file, "hatch.cross", Cross, 0f, 0.99f);
        CrossAngle = Number(file, "hatch.cross_angle", CrossAngle, 0f, 85f);
        CrossShare = Number(file, "hatch.cross_share", CrossShare, 0f, 1f);
        CrossLength = Number(file, "hatch.cross_length", CrossLength, 0.05f, 1f);
        BreakWidth = Number(file, "hatch.break_width", BreakWidth, 0f, 10f);
        CrossWidth = Number(file, "hatch.cross_width", CrossWidth, 0.1f, 1f);
        ToneDark = Number(file, "hatch.tone_dark", ToneDark, 0f, 1f);
        ToneLight = Number(file, "hatch.tone_light", ToneLight, ToneDark + 0.001f, 2f);
        Grain = Number(file, "hatch.grain", Grain, 0f, 1f);
        Patch = Number(file, "hatch.patch", Patch, 0f, 1f);
        Crease = Number(file, "hatch.crease", Crease, 0f, 1f);
        Reach = Number(file, "hatch.reach", Reach, 0.01f, 100f);
        Form = Number(file, "hatch.form", Form, 0f, 1f);
        Stain = Number(file, "hatch.stain", Stain, 0f, 1f);
        PaleLines = Number(file, "hatch.pale_lines", PaleLines, 0f, 1f);
        PaleInk = Number(file, "hatch.pale_ink", PaleInk, 0f, 1f);
        PaleStart = Number(file, "hatch.pale_start", PaleStart, 0f, 0.99f);
        PaleEnd = Number(file, "hatch.pale_end", PaleEnd, PaleStart + 0.01f, 1f);
        GrazeStart = Number(file, "hatch.graze_start", GrazeStart, 0f, 89f);
        GrazeEnd = Number(file, "hatch.graze_end", GrazeEnd, GrazeStart + 0.5f, 90f);
        FadeNear = Number(file, "hatch.fade_near", FadeNear, 0f, 10000f);
        FadeFar = Number(file, "hatch.fade_far", FadeFar, FadeNear + 0.01f, 10001f);
        FadeCurve = Number(file, "hatch.fade_curve", FadeCurve, 0.1f, 8f);
        FarWidth = Number(file, "hatch.far_width", FarWidth, 0.05f, 1f);
        FarSpacing = Number(file, "hatch.far_spacing", FarSpacing, 0.2f, 1f);
    }

    private static float Number(ParamFile file, string key, float fallback, float min, float max)
    {
        var value = file.GetFloat(key, fallback);
        return float.IsFinite(value) ? Math.Clamp(value, min, max) : Math.Clamp(fallback, min, max);
    }
}
