using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ZEngine.Render;

// CPU mirrors of the WGSL structs. Keep field order and padding identical to Shaders/*.wgsl.

/// <summary>WGSL <c>PaletteRegion</c> (32 bytes): the box of a region and the palettes it shows (<see cref="RegionPalettes"/>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuPaletteRegion
{
    public Vector3 Min;
    public uint Slot;
    public Vector3 Max;
    public uint Pad;
}

/// <summary>WGSL <c>PaletteBorder</c> (32 bytes): a face between two regions with different palettes.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuPaletteBorder
{
    public Vector3 Min;
    /// <summary>Indices into <see cref="FrameUniforms.PaletteRegions"/>: low 16 bits one side, high 16 bits the other.</summary>
    public uint Regions;
    public Vector3 Max;
    public float HalfWidth;
}

/// <summary>WGSL <c>AtmosphereRows</c> (16 bytes): the rows of one atmosphere profile (<see cref="FogUniforms.NoRow"/> = none) and its share.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuAtmosphere
{
    public uint SkyRow;
    public uint AmbientRow;
    public float Weight;
    public uint Pad;
}

[InlineArray(AtmosphereSet.MaxProfiles)]
public struct GpuAtmospheres
{
    private GpuAtmosphere _first;
}

[InlineArray(RegionPalettes.MaxRegions)]
public struct GpuPaletteRegions
{
    private GpuPaletteRegion _first;
}

[InlineArray(RegionPalettes.MaxBorders)]
public struct GpuPaletteBorders
{
    private GpuPaletteBorder _first;
}

/// <summary>
/// WGSL <c>Frame</c> uniform (3152 bytes). <see cref="ViewProj"/> / <see cref="InvViewProj"/> carry the TAA projection jitter
/// (geometry raster and depth reconstruction); the NoJitter matrices and <see cref="PrevViewProj"/> do not (motion
/// vectors, froxel rays). With TAA off both pairs are the same matrices.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FrameUniforms
{
    public Matrix4x4 ViewProj;
    public Matrix4x4 InvViewProj;
    public Vector3 CameraPosition;
    public uint LightCount;
    public Vector3 Ambient;
    public float Exposure;
    public Vector3 ClearColor;
    /// <summary>Palette layer blend: 0 = open, 1 = closed (1 - louver.openness).</summary>
    public float PaletteBlend;
    public Vector2 Viewport;
    public float LightScale;
    public float TextureLumaWeight;
    public float EdgeStrength;
    /// <summary>Present tone map (present.tonemap): 0 = clamp, 1 = Reinhard, 2 = shoulder above <see cref="Shoulder"/>.</summary>
    public uint Tonemap;
    /// <summary>present.shoulder: channels below it pass unchanged with tone map 2.</summary>
    public float Shoulder;
    /// <summary>bloom.intensity (0 when bloom is off or a debug view is shown).</summary>
    public float BloomIntensity;
    /// <summary>View-projection without the TAA jitter (motion vectors).</summary>
    public Matrix4x4 ViewProjNoJitter;
    /// <summary>Inverse of <see cref="ViewProjNoJitter"/> (froxel rays, background motion).</summary>
    public Matrix4x4 InvViewProjNoJitter;
    /// <summary>Unjittered view-projection of the previous frame (the current one when the TAA history is invalid).</summary>
    public Matrix4x4 PrevViewProj;
    /// <summary>TAA projection jitter in pixels: a world point lands this far from its unjittered pixel position (0 = TAA off).</summary>
    public Vector2 Jitter;
    /// <summary>TAA frame counter for the per-frame IGN offset (0 while TAA is off).</summary>
    public uint FrameIndex;
    /// <summary>palette.stepping 0..1: soft stair strength of surface rows with ramp.steps &gt; 0.</summary>
    public float PaletteStepping;
    /// <summary>palette.steps: level count of the surface stepping, 0 = each row's ramp.steps.</summary>
    public uint PaletteSteps;
    /// <summary>Seconds of render time (deterministic: frame counter / 60), drives foliage wind.</summary>
    public float Time;
    /// <summary><see cref="Time"/> of the previous frame (foliage motion vectors).</summary>
    public float PrevTime;
    /// <summary>1 = the present pass shows the vignette factor as grey (debug.view = vignette).</summary>
    public uint PostDebug;
    /// <summary>wind.*: xy = horizontal direction (world x, z), z = strength (m of sway at weight 1), w = speed (rad/s).</summary>
    public Vector4 Wind;
    /// <summary>Palette rows of the gbuffer.decal channels r, g, b (decal.row_r/g/b; <see cref="FogUniforms.NoRow"/> = off); w = <see cref="AmbientRow"/>.</summary>
    public uint DecalRowR;
    public uint DecalRowG;
    public uint DecalRowB;
    /// <summary>ambient.row: palette row coloring the indirect light of lit materials (D35; <see cref="FogUniforms.NoRow"/> = white). WGSL decal_rows.w.</summary>
    public uint AmbientRow;
    /// <summary>x = decal.dark_strength (channel a lowers 受光位置), y = foliage.translucency, z = wet.darken, w = wet.sheen (D23).</summary>
    public Vector4 DecalParams;
    /// <summary>x = vignette strength at the camera (after the post zones), y = post.vignette_inner, z = post.vignette_outer, w = post.dither.</summary>
    public Vector4 Post;
    /// <summary>0 = one palette everywhere (<see cref="RegionPalettes.Write"/>).</summary>
    public uint PaletteRegionCount;
    public uint PaletteBorderCount;
    /// <summary>Planar reflection: size of a pixel in pixels of the main picture, less 1; 0 in the main view.</summary>
    public float ExtraPixel;
    public uint PadPalette1;
    public GpuPaletteRegions PaletteRegions;
    public GpuPaletteBorders PaletteBorders;
    /// <summary>sky.intensity, sky.fog, sky.fog_bias of the weather (<see cref="AtmosphereSet"/>).</summary>
    public float SkyIntensity;
    public float SkyFog;
    public float SkyFogBias;
    /// <summary>Profiles in <see cref="Atmospheres"/>; 0 = the scene has none.</summary>
    public uint AtmosphereCount;
    public GpuAtmospheres Atmospheres;
}

/// <summary>WGSL <c>Taa</c> uniform (16 bytes) of the Taa resolve and sharpen passes.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct TaaUniforms
{
    /// <summary>taa.feedback: history share of a converged pixel (blend alpha = max(1 - feedback, 1 / (n + 1))).</summary>
    public float Feedback;
    /// <summary>taa.clip_gamma: neighborhood box = mean ± gamma × standard deviation (YCoCg).</summary>
    public float ClipGamma;
    /// <summary>taa.sharpen (0 = the sharpen pass copies; also 0 while TAA passes through).</summary>
    public float Sharpen;
    /// <summary>Valid history frames n (0 = no history: output = current).</summary>
    public float HistoryFrames;
}

/// <summary>
/// WGSL <c>Fog</c> uniform (240 bytes): fog.*, froxel.*, bloom.* and vol.* parameters, the atmosphere palette rows, the
/// louver wave and the previous frame's camera for the froxel history reprojection.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FogUniforms
{
    /// <summary>Row value for "palette has no such row".</summary>
    public const uint NoRow = 0xFFFFFFFF;

    /// <summary>View-projection of the previous frame (froxel history lookup).</summary>
    public Matrix4x4 PrevViewProj;
    public Vector3 PrevCameraPosition;
    /// <summary>1 = froxel fog on (fog.enabled).</summary>
    public uint Enabled;
    public float Density;
    public float HeightDensity;
    public float HeightBase;
    public float HeightFalloff;
    public float MaxFog;
    public float Albedo;
    public float InscatterScale;
    public float AmbientScale;
    public float PaletteScale;
    public float PhaseForward;
    public float PhaseBack;
    public float PhaseMix;
    /// <summary>Palette rows "fog" / "vol_sun" / "vol_lamp" or <see cref="NoRow"/> (hue = white).</summary>
    public uint FogRow;
    public uint SunRow;
    public uint LampRow;
    /// <summary>Froxel grid depth (froxel.slices).</summary>
    public uint Slices;
    /// <summary>Froxel grid width / height in froxels (ceil(target / froxel.tile_px)).</summary>
    public uint GridX;
    public uint GridY;
    public float TilePx;
    public float Near;
    public float Far;
    /// <summary>ln(far / near): slice coordinate w = ln(d / near) / ln(far / near).</summary>
    public float LogRatio;
    /// <summary>Louver period and open width in cookie texels (cookie.louver_period_px, x louver.openness).</summary>
    public float CookiePeriod;
    public float CookieOpen;
    public float BloomThreshold;
    /// <summary>Soft knee width = bloom.threshold x bloom.knee.</summary>
    public float BloomKnee;
    public float BloomEmissiveGain;
    /// <summary>Active bloom levels (bloom.mips).</summary>
    public uint BloomMips;
    /// <summary>2 tan(angle_eff / 2) of the froxel volume, angle_eff = light.sun_angle_deg × k(vol.edge_softness).</summary>
    public float VolSunTan;
    /// <summary>vol.sun_stepping / vol.sun_steps (0 = ramp.steps of row vol_sun).</summary>
    public float SunStepping;
    public uint SunSteps;
    /// <summary>vol.lamp_stepping / vol.lamp_steps (0 = ramp.steps of row vol_lamp).</summary>
    public float LampStepping;
    public uint LampSteps;
    public uint Pad0;
    public uint Pad1;
    public uint Pad2;
    /// <summary>Color of the added bloom (bloom.tint).</summary>
    public Vector3 BloomTint;
    /// <summary>bloom.scatter: 0 = the levels add up, above = share of the wider level in each mix.</summary>
    public float BloomScatter;
}

/// <summary>
/// WGSL <c>FroxelDispatch</c> (one 256-byte dynamic-offset slot per inject dispatch): jitter offset in froxels and how
/// the history is combined.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FroxelDispatch
{
    /// <summary>No history: out = current.</summary>
    public const uint HistoryNone = 0;
    /// <summary>Converge iteration: history read at the same froxel, out = mix(current, history, weight).</summary>
    public const uint HistorySame = 1;
    /// <summary>Normal frame: history reprojected with the previous view-projection.</summary>
    public const uint HistoryReproject = 2;

    public Vector3 Jitter;
    public float HistoryWeight;
    public uint HistoryMode;
    public uint Pad0;
    /// <summary>Unit-disc offset of the sun shadow lookup (<see cref="RampMath.Disc"/>), scaled by the vol penumbra radius.</summary>
    public Vector2 Disc;
}

/// <summary>
/// WGSL <c>Instance</c> (64 bytes): one mesh instance slot (<see cref="MeshDrawResources"/>). The rows hold the affine
/// world transform in the row-vector convention of System.Numerics (world = p x M): world.x = dot(Row0, (p, 1)), so
/// Row0 = (M11, M21, M31, M41). The base color's alpha is not stored (nothing reads it). <see cref="Point"/>,
/// <see cref="Vector"/>, <see cref="Normal"/> and <see cref="Mirrored"/> mirror <c>instance_point</c>, <c>instance_vector</c>,
/// <c>instance_normal</c> and <c>instance_mirrored</c> of common.wgsl.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuMeshInstance
{
    public Vector4 Row0;
    public Vector4 Row1;
    public Vector4 Row2;
    public Vector3 BaseColor;
    public uint Material;

    public static GpuMeshInstance From(in Matrix4x4 world, Vector4 baseColor, int material) => new()
    {
        Row0 = new Vector4(world.M11, world.M21, world.M31, world.M41),
        Row1 = new Vector4(world.M12, world.M22, world.M32, world.M42),
        Row2 = new Vector4(world.M13, world.M23, world.M33, world.M43),
        BaseColor = new Vector3(baseColor.X, baseColor.Y, baseColor.Z),
        Material = (uint)material,
    };

    /// <summary>Whether the transform mirrors the mesh, so that its triangles wind the other way round.</summary>
    public readonly bool Mirrored => Vector3.Dot(new Vector3(Row0.X, Row0.Y, Row0.Z), Vector3.Cross(new Vector3(Row1.X, Row1.Y, Row1.Z), new Vector3(Row2.X, Row2.Y, Row2.Z))) < 0f;

    /// <summary>World position of model point <paramref name="p"/>.</summary>
    public readonly Vector3 Point(Vector3 p)
    {
        var h = new Vector4(p, 1f);
        return new Vector3(Vector4.Dot(Row0, h), Vector4.Dot(Row1, h), Vector4.Dot(Row2, h));
    }

    /// <summary>World direction of model direction <paramref name="v"/> (no translation).</summary>
    public readonly Vector3 Vector(Vector3 v)
    {
        var h = new Vector4(v, 0f);
        return new Vector3(Vector4.Dot(Row0, h), Vector4.Dot(Row1, h), Vector4.Dot(Row2, h));
    }

    /// <summary>
    /// World normal of model normal <paramref name="n"/>, not normalized: the cofactor matrix of the linear part times
    /// the sign of its determinant, which points like the inverse transpose also under mirroring.
    /// </summary>
    public readonly Vector3 Normal(Vector3 n)
    {
        var c0 = new Vector3(Row0.X, Row1.X, Row2.X);
        var c1 = new Vector3(Row0.Y, Row1.Y, Row2.Y);
        var c2 = new Vector3(Row0.Z, Row1.Z, Row2.Z);
        var m = Vector3.Cross(c1, c2) * n.X + Vector3.Cross(c2, c0) * n.Y + Vector3.Cross(c0, c1) * n.Z;
        var determinant = Vector3.Dot(c0, Vector3.Cross(c1, c2));
        if (determinant < 0f)
            return -m;
        if (determinant > 0f)
            return m;
        return Vector3.Zero;
    }
}

/// <summary>
/// WGSL <c>InstanceMotion</c> of geometry.wgsl (48 bytes): the transform rows a moving mesh instance was drawn with in
/// the previous frame, laid out like the rows of <see cref="GpuMeshInstance"/>. One entry per dynamic instance
/// (<see cref="MeshMotionTable"/>), not per slot.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuMeshMotion : IEquatable<GpuMeshMotion>
{
    public Vector4 Row0;
    public Vector4 Row1;
    public Vector4 Row2;

    public static GpuMeshMotion From(in Matrix4x4 world) => new()
    {
        Row0 = new Vector4(world.M11, world.M21, world.M31, world.M41),
        Row1 = new Vector4(world.M12, world.M22, world.M32, world.M42),
        Row2 = new Vector4(world.M13, world.M23, world.M33, world.M43),
    };

    /// <summary>World position of model point <paramref name="p"/> (<c>motion_point</c> of geometry.wgsl).</summary>
    public readonly Vector3 Point(Vector3 p)
    {
        var h = new Vector4(p, 1f);
        return new Vector3(Vector4.Dot(Row0, h), Vector4.Dot(Row1, h), Vector4.Dot(Row2, h));
    }

    public readonly bool Equals(GpuMeshMotion other) => Row0 == other.Row0 && Row1 == other.Row1 && Row2 == other.Row2;

    public override readonly bool Equals(object? obj) => obj is GpuMeshMotion other && Equals(other);

    public override readonly int GetHashCode() => HashCode.Combine(Row0, Row1, Row2);

    public static bool operator ==(GpuMeshMotion a, GpuMeshMotion b) => a.Equals(b);

    public static bool operator !=(GpuMeshMotion a, GpuMeshMotion b) => !a.Equals(b);
}

/// <summary>WGSL <c>Material</c> (128 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuMaterial
{
    public uint PaletteRow;
    public float CoeffA;
    public float T;
    public float NormalScale;
    public Vector3 AverageColor;
    public uint Emissive;
    public float OcclusionStrength;
    public uint SecondaryRow;
    public float SecondaryWeight;
    /// <summary>D22 小尺度 AO 强度 (per material, default 1): scales ao.strength of the small-radius AO.</summary>
    public float SmallAoStrength;
    /// <summary>Linear color of emissive surfaces (.materials emissive_color); used when <see cref="HasEmissiveColor"/> = 1.</summary>
    public Vector3 EmissiveColor;
    public uint HasEmissiveColor;
    /// <summary>
    /// Bit 0 (<see cref="FoliageFlag"/>) = foliage (alpha-tested card, vertex color = wind weight / phase / luminance,
    /// foliage.translucency); bit 1 (<see cref="LitFlag"/>) = D35 shading model lit; bit 2 (<see cref="SkyFlag"/>) = emissive of
    /// kind sky (FogApply leaves it unfogged); bit 3 (<see cref="HatchFlag"/>) = pen strokes (hatch.wgsl);
    /// bit 4 (<see cref="HatchAlongUFlag"/>) = they follow the u axis of the texture;
    /// bits 7 and 8 (<see cref="OutlineFoliageFlag"/>, <see cref="OutlineDecorFlag"/>) = contour lines of plants or props (outline.wgsl).
    /// </summary>
    public uint Flags;
    public const uint FoliageFlag = 1u;
    public const uint LitFlag = 2u;
    public const uint SkyFlag = 4u;
    public const uint HatchFlag = 8u;
    public const uint HatchAlongUFlag = 16u;
    public const uint OutlineFoliageFlag = 128u;
    public const uint OutlineDecorFlag = 256u;
    /// <summary>Alpha cutoff of foliage cards (atlas A).</summary>
    public float AlphaCutoff;
    /// <summary>Wrap lighting (cards and grass, 0 on meshes): N·L remapped to (N·L + wrap) / (1 + wrap).</summary>
    public float Wrap;
    /// <summary>Foliage wind multiplier (scales wind.strength).</summary>
    public float Wind;
    /// <summary>Layer 2 material mask amounts: x moss, y streak, z dust.</summary>
    /// <summary>Layer 2 amounts: moss, streak, dust, grime.</summary>
    public Vector4 Weather;
    /// <summary>D23 wet surface 0..1 (.materials wetness).</summary>
    public float Wetness;
    /// <summary>Rain wetness speed exponent (.materials rain_dry, default 1): rain wetness = surface^RainDry (rain.wgsl).</summary>
    public float RainDry;
    /// <summary>D33 highlight strength (.materials specular), 0 = none; only with <see cref="LitFlag"/>.</summary>
    public float Specular;
    /// <summary>D33 size of the highlight (.materials roughness).</summary>
    public float Roughness;
    /// <summary>Painted band highlight of rough metal (.materials brush_light, brush_light.wgsl), 0 = none; only with <see cref="LitFlag"/>.</summary>
    public float BrushLight;
    /// <summary>Light through a thin sheet (.materials and .dressing transmission, transmission.wgsl), 0 = none.</summary>
    public float Transmission;
    /// <summary>Palette row that colors it; <see cref="NoRow"/> = the color of the lit side.</summary>
    public uint TransmissionRow;
    /// <summary>Thickest body it gets through (m).</summary>
    public float TransmissionDepth;
    /// <summary>WGSL NO_ROW.</summary>
    public const uint NoRow = 0xFFFFFFFFu;
}

/// <summary>WGSL <c>Moisture</c> (moisture.wgsl, 80 bytes, uniform): where the moisture field lies (<see cref="MoistureData"/> or <see cref="MoistureWindow"/>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuMoisture
{
    public Vector3 Min;
    /// <summary>0 = no field.</summary>
    public float Present;
    public Vector3 InverseSize;
    /// <summary>1 = the window of a streamed world.</summary>
    public float Windowed;
    public Vector3 BoxMin;
    public float Base;
    public Vector3 BoxMax;
    public float Pad0;
    public Vector4 Height;
}

/// <summary>WGSL <c>Weathering</c> (96 bytes, uniform): layer 2 material mask parameters (<see cref="Weathering"/>).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuWeathering
{
    public uint MossRow;
    public uint StreakRow;
    public uint DustRow;
    /// <summary>0 = mask off (no weathering.* keys): the geometry pass writes the material's own secondary row.</summary>
    public uint Enabled;
    /// <summary>up0, up1 (normal.y ramp), moisture threshold, breakup.</summary>
    public Vector4 Moss;
    /// <summary>threshold, breakup (moisture shift), noise cell width, length (m).</summary>
    public Vector4 Streak;
    /// <summary>threshold, breakup, noise scale (m); w = moss noise scale (m).</summary>
    public Vector4 Dust;
    /// <summary>threshold, breakup, texture AO weight, noise scale (m): crevice grime from the _CAVITY vertex attribute.</summary>
    public Vector4 Grime;
    public uint GrimeRow;
    public uint Pad0;
    public uint Pad1;
    public uint Pad2;
}

/// <summary>WGSL <c>Decal</c> (176 bytes): one projected box decal (D21 secondary rows via gbuffer.decal).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuDecal
{
    /// <summary>Unit cube (-0.5..0.5) to world.</summary>
    public Matrix4x4 Model;
    /// <summary>World to unit cube.</summary>
    public Matrix4x4 InvModel;
    /// <summary>Atlas uv rect: u0, v0, du, dv.</summary>
    public Vector4 Rect;
    /// <summary>gbuffer.decal channel weights (r, g, b, a) times atlas R (intensity mask).</summary>
    public Vector4 Weights;
    /// <summary>Channel weights times atlas G (core mask), added.</summary>
    public Vector4 CoreWeights;
}

/// <summary>WGSL <c>Light</c> (96 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuLight
{
    public Vector3 Position;
    public uint Kind;
    public Vector3 Direction;
    public float Range;
    public Vector3 Color;
    public float Intensity;
    public float InnerCos;
    public float OuterCos;
    public uint CookieLayer;
    public float CookieScale;
    /// <summary>First layer in shadow.local (point: 6 consecutive faces +X,-X,+Y,-Y,+Z,-Z).</summary>
    public uint ShadowLayer;
    /// <summary>0 = no shadow; 1 = shadowed (main directional light uses shadow.cascades).</summary>
    public uint Shadowed;
    /// <summary>Local lights: shadow-map texel world size at 1 m distance (2 tan(fov/2) / size).</summary>
    public float ShadowTexelPerMeter;
    /// <summary>D22 dye strength (0 = light only moves the palette lookup).</summary>
    public float Tint;
    /// <summary>Volumetric strength multiplier (params light.&lt;name&gt;.vol_intensity).</summary>
    public float VolIntensity;
    /// <summary>Volumetric range in meters for point/spot lights, 0 = <see cref="Range"/> (light.&lt;name&gt;.vol_range).</summary>
    public float VolRange;
    /// <summary>Radius of the body that glows (<see cref="Light.IsGlow"/>), 0 = a point: the light no longer grows without end close to its center.</summary>
    public float Size;
    public uint Pad0;
}

[InlineArray(ShadowUniforms.MaxCascades)]
public struct CascadeMatrices
{
    private Matrix4x4 _element;
}

/// <summary>WGSL <c>Shadow</c> uniform (432 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct ShadowUniforms
{
    public const int MaxCascades = 4;

    public CascadeMatrices CascadeViewProj;
    /// <summary>Far end of each cascade as view depth (distance along the camera forward axis).</summary>
    public Vector4 CascadeFar;
    /// <summary>World size of one shadow-map texel per cascade.</summary>
    public Vector4 CascadeTexel;
    public Vector3 CameraForward;
    public uint CascadeCount;
    /// <summary>Main light rotation (world -> light space, no translation); cookie uv = xy * cookie_scale.</summary>
    public Matrix4x4 LightRotation;
    /// <summary>Index of the main (cascaded) directional light, or <see cref="NoLight"/>.</summary>
    public uint MainLight;
    public uint DebugView;
    public float PcfRadius;
    /// <summary>Normal offset in meters per meter of texel size (shadow.normal_offset / cascade 0 texel size).</summary>
    public float OffsetPerTexel;
    public float TerminatorWidth;
    public float CascadeSize;
    public float LocalSize;
    public float MaxDistance;
    /// <summary>Depth range in meters of each cascade's orthographic projection (far - near): shadow-map depth to meters.</summary>
    public Vector4 CascadeDepthRange;
    /// <summary>
    /// 2 tan(angle_eff / 2), angle_eff = light.sun_angle_deg × k(shadow.edge_softness): surface penumbra width per meter
    /// between occluder and receiver (PCSS) or louver and receiver (cookie).
    /// </summary>
    public float SunTan;
    /// <summary>1 = PCSS on the main light (shadow.pcss).</summary>
    public uint Pcss;
    /// <summary>Blocker search radius and largest PCF radius in texels (shadow.pcss_max_px).</summary>
    public float PcssMaxPx;
    /// <summary>World height of the louver for the main light cookie penumbra (cookie.source_y, 0 = scene top).</summary>
    public float CookieSourceY;

    public const uint NoLight = 0xFFFFFFFF;
}

/// <summary>
/// WGSL <c>Probe</c> uniform (96 bytes): probe grid placement and runtime probe.* parameters. Probe (x, y, z) stands at
/// Origin + (x, y, z) x Spacing and its texel is (x, y, z) &amp; Wrap.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct ProbeUniforms
{
    public Vector3 Origin;
    public float Spacing;

    /// <summary>First probe that is there on every axis.</summary>
    public int LowX;
    public int LowY;
    public int LowZ;
    /// <summary>1 = a baked grid is bound and probe.enabled = 1; 0 = the shaders use light.ambient only.</summary>
    public uint Enabled;

    /// <summary>Last probe that is there.</summary>
    public int HighX;
    public int HighY;
    public int HighZ;
    /// <summary>What the sky coefficients are multiplied with (probe.sky_radiance).</summary>
    public float SkyRadiance;

    /// <summary>Size of the window - 1 (powers of two), all bits for the grid of a whole scene.</summary>
    public int WrapX;
    public int WrapY;
    public int WrapZ;
    /// <summary>Texels along z from the open louver coefficients to the closed ones; 0 = both are the same.</summary>
    public int ClosedOffset;
    public float Intensity;
    public float NormalBias;
    public float AoStrength;
    /// <summary>1 / the probes over which a window fades to light.ambient at its edge; 0 = the grid goes on beyond its edge.</summary>
    public float Fade;

    /// <summary>Texels along z from the open louver coefficients to those of the sky.</summary>
    public int SkyOffset;
    /// <summary>How much of the closed louver coefficients is in the light now.</summary>
    public float ClosedShare;
    public int Pad0;
    public int Pad1;
}
