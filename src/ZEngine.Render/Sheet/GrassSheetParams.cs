using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ZEngine.Render;

/// <summary>One number of <see cref="GrassSheetParams"/>: its .params key is <c>sheet.</c> + <paramref name="Name"/>. Derived ones have no key.</summary>
public readonly record struct GrassSheetParam(string Name, float Min, float Max, bool Derived = false);

/// <summary>
/// The numbers of the grass sheet's look (docs/草浪.md), both the parsed settings and the WGSL <c>GrassSheetParams</c>
/// (sheet_common.wgsl): <see cref="All"/>, the fields and the shader struct are in the same order, one float each. The
/// defaults are the scene the effect was ported from.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GrassSheetParams()
{
    /// <summary>Height of the sheet (m).</summary>
    public float CanopyHeight = 0.593f;
    /// <summary>The grass shrinks to nothing over this distance from the edge of the area (m).</summary>
    public float EdgeFade = 7.59f;
    /// <summary>How far shade moves toward the shadow ramp.</summary>
    public float ShadowDepth = 0.456f;
    /// <summary>Place on the color ramps before all variation.</summary>
    public float BaseTone = 0.58f;
    /// <summary>Frequency of the slow color variation (1/m).</summary>
    public float NoiseScale = 0.222f;
    /// <summary>Its strength.</summary>
    public float NoiseStrength = 0.285f;
    /// <summary>Tone lost where the sun is blocked.</summary>
    public float ShadowTone = 0.255f;
    /// <summary>Outline of a blade: 1 = triangle, more = fuller.</summary>
    public float BladeFullness = 1.4f;
    /// <summary>Tone difference between blades.</summary>
    public float BladeToneVariation = 0.12f;
    /// <summary>Average tuft size (m).</summary>
    public float TuftSize = 0.2f;
    /// <summary>Its spread.</summary>
    public float TuftSizeVariation = 0.456f;
    /// <summary>Share of raised (lighter) tufts.</summary>
    public float TuftCoverage = 0.604f;
    /// <summary>Share of blades removed from every tuft.</summary>
    public float TuftCull;
    /// <summary>Tone difference between tufts.</summary>
    public float TuftToneVariation = 0.12f;
    /// <summary>Extra tone of raised tufts.</summary>
    public float TuftRaisedTone = 0.1f;
    /// <summary>Size of the areas of long and short grass (m).</summary>
    public float DetailPatchSize = 5f;
    /// <summary>How much shorter the short areas are.</summary>
    public float DetailSizeVariation = 0.4f;
    /// <summary>Share of blades missing in the short areas.</summary>
    public float DetailPatchCull;
    /// <summary>Chance of groups of tall thin blades.</summary>
    public float DetailTallChance = 0.25f;
    /// <summary>Their height factor.</summary>
    public float DetailTallHeight = 1.6f;
    /// <summary>Slope toward the sun where the sunlit color starts.</summary>
    public float HighlightThreshold = -0.05f;
    /// <summary>Width of that transition.</summary>
    public float HighlightSoftness = 0.7f;
    /// <summary>How strongly the waves tilt the light.</summary>
    public float HighlightNormalStrength = 2.5f;
    /// <summary>Chance of a group of gold blades.</summary>
    public float GoldTuftChance = 0.206f;
    /// <summary>Gold blades per group.</summary>
    public float GoldPerTuft = 2.18f;
    /// <summary>Their height factor.</summary>
    public float GoldHeight = 1.345f;
    /// <summary>0 = gold blades shine along their whole length, higher = only toward the tip.</summary>
    public float GoldTipFocus;
    /// <summary>0 = gold blades shine all the time, 1 = only in flashes as the wind bends them.</summary>
    public float GoldSparkle;
    /// <summary>Flashes per radian of bend.</summary>
    public float GoldSparkleRate = 1.5f;
    /// <summary>0 = flashes ignore where sun and camera are, 1 = only blades that mirror the sun to the camera flash.</summary>
    public float GoldReflect;
    /// <summary>Distance from which gold blades fade (m), 0 = never.</summary>
    public float GoldFadeDistance;
    /// <summary>Tone gained toward the tip.</summary>
    public float TipTone = 0.12f;
    /// <summary>Sunlight through the grass.</summary>
    public float Transmission = 0.8f;
    /// <summary>How fast thickness swallows it (1/m).</summary>
    public float TransmissionDensity = 4f;
    /// <summary>How much less light passes inside lit areas than at their edges.</summary>
    public float LitCore = 0.6f;
    /// <summary>Height of the mounds (m), 0 = flat.</summary>
    public float TerrainHeight = 1.2f;
    /// <summary>Their size (m).</summary>
    public float TerrainSize = 9f;
    /// <summary>0 = round mounds, 1 = winding ridges.</summary>
    public float TerrainRidge = 0.6f;
    /// <summary>Picks another piece of terrain (m).</summary>
    public float TerrainOffsetX = 90f;
    /// <summary>Picks another piece of terrain (m).</summary>
    public float TerrainOffsetZ = 53f;
    /// <summary>How strongly the mounds tilt the light.</summary>
    public float TerrainContrast = 1.43f;
    /// <summary>Shade on slopes facing away from the sun.</summary>
    public float BackShade = 0.6f;
    /// <summary>Shadow of mounds and waves on the grass.</summary>
    public float ReliefShadow = 0.85f;
    /// <summary>Its length factor.</summary>
    public float ReliefShadowLength = 1f;
    /// <summary>Tone difference of the flat color patches.</summary>
    public float PatchStrength = 0.239f;
    /// <summary>Their size (m).</summary>
    public float PatchSize = 2.77f;
    /// <summary>Its spread.</summary>
    public float PatchSizeVariation = 0.648f;
    /// <summary>Raggedness of their borders.</summary>
    public float PatchRoughness = 0.606f;
    /// <summary>Derived: number of lit ramp steps.</summary>
    public float PatchLevels;
    /// <summary>Cloud shadow.</summary>
    public float CloudStrength = 0.9f;
    /// <summary>Share of the area in cloud shadow.</summary>
    public float CloudCoverage = 0.35f;
    /// <summary>Size of the shadows (m).</summary>
    public float CloudSize = 3.5f;
    /// <summary>Half width of their edge (m).</summary>
    public float CloudSoftness = 0.7f;
    /// <summary>Raggedness of the edge.</summary>
    public float CloudRoughness = 0.45f;
    /// <summary>Band along the edge where light passes through (m).</summary>
    public float CloudEdgeWidth = 1.5f;
    /// <summary>Derived: wind_direction.</summary>
    public float WindX;
    /// <summary>Derived: wind_direction.</summary>
    public float WindZ;
    /// <summary>Speed the gusts travel at (m/s).</summary>
    public float WindSpeed = 3.37f;
    /// <summary>Size of the light breeze's waves (m).</summary>
    public float BreezeScale = 4f;
    /// <summary>Share of the height they take.</summary>
    public float BreezeHeight = 0.25f;
    /// <summary>Strength of the wind's fluctuation, 0 = breeze only.</summary>
    public float Gustiness = 1f;
    /// <summary>Average wind load.</summary>
    public float GustMean = 0.25f;
    /// <summary>Seconds between gusts.</summary>
    public float GustPeriod = 7f;
    /// <summary>Seconds the grass takes to stand up again.</summary>
    public float GustRelease = 0.4f;
    /// <summary>Width of a front (m).</summary>
    public float GustFront = 14f;
    /// <summary>Swings per second after a gust, 0 = none.</summary>
    public float ReboundFrequency = 1.4f;
    /// <summary>How fast the swinging dies down.</summary>
    public float ReboundDamping = 0.25f;
    /// <summary>Curvature of the pressed arcs.</summary>
    public float GustBow = 0.947f;
    /// <summary>Share of the height an arc presses down.</summary>
    public float GustPressDepth = 0.9f;
    /// <summary>How fast the grass rises behind the front.</summary>
    public float GustFalloff = 3f;
    /// <summary>Width of the front edge (m).</summary>
    public float GustEdgeWidth = 0.3f;
    /// <summary>Raggedness of the front (m).</summary>
    public float GustWobble = 0.4f;
    /// <summary>Share of thin spots.</summary>
    public float SparseCoverage = 0.27f;
    /// <summary>Their size (m).</summary>
    public float SparseSize = 1.96f;
    /// <summary>Blades are drawn up to this distance (m).</summary>
    public float BladeRadius = 30f;
    /// <summary>Full density up to this distance (m), thinner beyond.</summary>
    public float BladeFullRadius = 7f;
    /// <summary>Distance between blades at full density (m).</summary>
    public float BladeSpacing = 0.035f;
    /// <summary>Length / height of the sheet.</summary>
    public float BladeLength = 1.25f;
    /// <summary>Spread of the length.</summary>
    public float BladeLengthVariation = 0.35f;
    /// <summary>Half width at the root (m).</summary>
    public float BladeHalfWidth = 0.007f;
    /// <summary>Bend without wind (rad).</summary>
    public float BladeRestBend = 0.45f;
    /// <summary>Bend in full wind (rad).</summary>
    public float BladeWindBend = 1.3f;
    /// <summary>How much the blades of a tuft bend the same way.</summary>
    public float BladeTuftCohesion = 0.7f;
    /// <summary>Fast trembling (rad).</summary>
    public float BladeFlutter = 0.08f;
    /// <summary>Height of the surface under the blades / height of the sheet.</summary>
    public float FloorHeight = 0.25f;
    /// <summary>Darkening with depth below the tips (1/m).</summary>
    public float Occlusion = 3.5f;
    /// <summary>Brightness left at the roots.</summary>
    public float RootDarken = 0.55f;
    /// <summary>Glow looking into the sun.</summary>
    public float Backlight = 0.5f;
    /// <summary>Shine along the blades.</summary>
    public float Gloss = 0.35f;
    /// <summary>Sharpness of the shine.</summary>
    public float GlossPower = 40f;
    /// <summary>How far tips reach out of shadow as if the blade were longer: 0 as long as it is, 2 up to three times.</summary>
    public float SunReach = 1f;
    /// <summary>Share of the blade, from the tip, that <see cref="SunReach"/> acts on.</summary>
    public float SunReachRange = 1f;
    /// <summary>Distance where blades start to break into dots (m).</summary>
    public float DotStart = 16.1f;
    /// <summary>Distance where all chosen ones are dotted (m).</summary>
    public float DotFull = 28.4f;
    /// <summary>Share of dotted blades.</summary>
    public float DotAmount;

    /// <summary>Every field in order, with the range its key is clamped to.</summary>
    public static readonly GrassSheetParam[] All =
    [
        new("canopy_height", 0.1f, 2f),
        new("edge_fade", 0f, 20f),
        new("shadow_depth", 0f, 1f),
        new("base_tone", 0f, 1f),
        new("noise_scale", 0.01f, 2f),
        new("noise_strength", 0f, 1f),
        new("shadow_tone", 0f, 1f),
        new("blade_fullness", 1f, 4f),
        new("blade_tone_variation", 0f, 0.6f),
        new("tuft_size", 0f, 2f),
        new("tuft_size_variation", 0f, 0.9f),
        new("tuft_coverage", 0f, 1f),
        new("tuft_cull", 0f, 1f),
        new("tuft_tone_variation", 0f, 1f),
        new("tuft_raised_tone", -0.5f, 0.5f),
        new("detail_patch_size", 0.5f, 20f),
        new("detail_size_variation", 0f, 0.95f),
        new("detail_patch_cull", 0f, 1f),
        new("detail_tall_chance", 0f, 1f),
        new("detail_tall_height", 0.5f, 3f),
        new("highlight_threshold", -0.2f, 0.8f),
        new("highlight_softness", 0.005f, 1f),
        new("highlight_normal_strength", 0f, 8f),
        new("gold_tuft_chance", 0f, 1f),
        new("gold_per_tuft", 0f, 10f),
        new("gold_height", 0.5f, 3f),
        new("gold_tip_focus", 0f, 6f),
        new("gold_sparkle", 0f, 1f),
        new("gold_sparkle_rate", 0.2f, 6f),
        new("gold_reflect", 0f, 1f),
        new("gold_fade_distance", 0f, 60f),
        new("tip_tone", 0f, 0.6f),
        new("transmission", 0f, 1f),
        new("transmission_density", 0f, 20f),
        new("lit_core", 0f, 1f),
        new("terrain_height", 0f, 5f),
        new("terrain_size", 2f, 60f),
        new("terrain_ridge", 0f, 1f),
        new("terrain_offset_x", -10000f, 10000f),
        new("terrain_offset_z", -10000f, 10000f),
        new("terrain_contrast", 0f, 6f),
        new("back_shade", 0f, 1f),
        new("relief_shadow", 0f, 1f),
        new("relief_shadow_length", 0.2f, 4f),
        new("patch_strength", 0f, 0.6f),
        new("patch_size", 0.3f, 10f),
        new("patch_size_variation", 0f, 1f),
        new("patch_roughness", 0f, 2f),
        new("patch_levels", 0f, 0f, true),
        new("cloud_strength", 0f, 1f),
        new("cloud_coverage", 0f, 1f),
        new("cloud_size", 2f, 60f),
        new("cloud_softness", 0.02f, 5f),
        new("cloud_roughness", 0f, 3f),
        new("cloud_edge_width", 0.02f, 5f),
        new("wind_x", 0f, 0f, true),
        new("wind_z", 0f, 0f, true),
        new("wind_speed", 0f, 15f),
        new("breeze_scale", 0.5f, 30f),
        new("breeze_height", 0f, 0.5f),
        new("gustiness", 0f, 1f),
        new("gust_mean", 0.02f, 1f),
        new("gust_period", 1f, 30f),
        new("gust_release", 0.05f, 5f),
        new("gust_front", 2f, 60f),
        new("rebound_frequency", 0f, 4f),
        new("rebound_damping", 0.05f, 1f),
        new("gust_bow", 0f, 1.5f),
        new("gust_press_depth", 0f, 0.95f),
        new("gust_falloff", 0.1f, 10f),
        new("gust_edge_width", 0.05f, 2f),
        new("gust_wobble", 0f, 2f),
        new("sparse_coverage", 0f, 1f),
        new("sparse_size", 0.3f, 10f),
        new("blade_radius", 5f, 60f),
        new("blade_full_radius", 2f, 30f),
        new("blade_spacing", 0.02f, 0.2f),
        new("blade_length", 0.5f, 2.5f),
        new("blade_length_variation", 0f, 0.8f),
        new("blade_half_width", 0.001f, 0.03f),
        new("blade_rest_bend", 0f, 1.5f),
        new("blade_wind_bend", 0f, 2f),
        new("blade_tuft_cohesion", 0f, 1f),
        new("blade_flutter", 0f, 0.5f),
        new("floor_height", 0f, 1f),
        new("occlusion", 0f, 12f),
        new("root_darken", 0f, 1f),
        new("backlight", 0f, 2f),
        new("gloss", 0f, 2f),
        new("gloss_power", 4f, 200f),
        new("sun_reach", 0f, 4f),
        new("sun_reach_range", 0.05f, 1f),
        new("dot_start", 0f, 60f),
        new("dot_full", 0f, 60f),
        new("dot_amount", 0f, 1f),
    ];

    /// <summary>The field of <see cref="All"/>[<paramref name="index"/>].</summary>
    [UnscopedRef]
    public ref float this[int index] => ref Unsafe.Add(ref CanopyHeight, index);
}
