using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>Lighting debug output (param debug.view).</summary>
public enum DebugView
{
    None = 0,
    /// <summary>Main light shadow factor as grey.</summary>
    Shadow = 1,
    /// <summary>Cascade index as color (shaded by the main light shadow factor).</summary>
    Cascade = 2,
    /// <summary>Main light cookie value as grey.</summary>
    Cookie = 3,
    /// <summary>D21 受光位置 (after ramp and AO) as grey.</summary>
    LightPos = 4,
    /// <summary>Primary palette row as a hash color.</summary>
    Row = 5,
    /// <summary>Effective t as heat: 0 grey, 1 red.</summary>
    T = 6,
    /// <summary>Froxel fog amount 1 - T (capped by fog.max) as grey.</summary>
    Fog = 7,
    /// <summary>Luminance of the froxel in-scatter added to the pixel as grey.</summary>
    Volumetric = 8,
    /// <summary>Probe indirect light E_probe mapped like 受光位置 (1 - exp(-E x light_scale)) as grey.</summary>
    Indirect = 9,
    /// <summary>Interpolated probe AO as grey.</summary>
    ProbeAo = 10,
    /// <summary>Validity of the nearest probe as grey (black = inside geometry).</summary>
    ProbeValidity = 11,
    /// <summary>D22 AO breakdown: probe AO factor after probe.ao_strength as grey.</summary>
    AoProbe = 12,
    /// <summary>D22 AO breakdown: small-radius AO (GTAO) after ao.strength and the material ao_small as grey.</summary>
    AoSmall = 13,
    /// <summary>D22 AO breakdown: creature capsule occlusion of the indirect light as grey.</summary>
    AoCapsule = 14,
    /// <summary>D22 AO breakdown: everything that scales the indirect light (probe × small × texture AO × capsule) as grey.</summary>
    Ao = 15,
    /// <summary>Rain wetness (docs/雨淋潮湿.md): r = rain share of the surface wetness, g = puddle, b = droplet coverage.</summary>
    Rain = 16,
    /// <summary>Vignette factor of the present pass as grey (white = untouched), after the post zones.</summary>
    Vignette = 17,
    /// <summary>The scene's baked moisture field at each surface as grey (black = dry or no field).</summary>
    Moisture = 18,
    /// <summary>Lights in the pixel's cluster cell (docs/渲染收尾.md 第 4 节): black 0, red 4, yellow 16, white 64.</summary>
    ClusterLights = 19,
    /// <summary>Decals in the pixel's cluster cell, same colors: how many decals the decal pass walks there.</summary>
    ClusterDecals = 20,
    /// <summary>Screen-space contact shadow visibility of the main light (shadow.contact.*) as grey; white where it is off.</summary>
    ContactShadow = 21,
    /// <summary>The baked probes drawn as balls in space, colored by density level: blue finest, yellow x2, red x4 (<see cref="ProbeBricks"/>).</summary>
    ProbeLevels = 22,
    /// <summary>How many of the eight probes around a surface point a wall hides: blue none, yellow more; red = no probe on this side is left.</summary>
    ProbeBlocked = 23,
    /// <summary>The palettes each surface is drawn with as one color per slot, mixed where regions meet (<see cref="RegionPalettes"/>).</summary>
    PaletteRegion = 24,
    /// <summary>Where the pen strokes are (hatch.*), white on black; black on materials without hatch = 1.</summary>
    Hatch = 25,
    /// <summary>Level of detail each mesh is drawn with (lod.*): green the finest, then yellow, orange, red; grey = the model has only one.</summary>
    Lod = 26,
    /// <summary>Only the light that comes through thin surfaces (materials with transmission), as grey.</summary>
    Transmission = 27,
}

/// <summary>Values driven by the parameter file (hot reloadable).</summary>
public sealed class RenderSettings
{
    public float CameraSpeed { get; set; } = 4f;

    public float CameraSensitivity { get; set; } = 0.003f;

    public float FovDegrees { get; set; } = 60f;

    /// <summary>Multiplies direct light (glTF candela / lux) before tone mapping.</summary>
    public float Exposure { get; set; } = 1f;

    public Vector3 Ambient { get; set; } = new(0.03f, 0.035f, 0.045f);

    /// <summary>Linear background color (goes through the same present step, tone map or not, as the scene).</summary>
    public Vector3 ClearColor { get; set; } = new(0.02f, 0.02f, 0.03f);

    /// <summary>
    /// Louver-open palette (scene.palette_open): a .palette path relative to the params file, or "default" for the
    /// built-in grey palette. Loaded by the application (<see cref="PaletteSource"/>), not by the renderer.
    /// </summary>
    public string PaletteOpen { get; set; } = PaletteFile.BuiltinName;

    /// <summary>Louver-closed palette (scene.palette_closed), same rules as <see cref="PaletteOpen"/>.</summary>
    public string PaletteClosed { get; set; } = PaletteFile.BuiltinName;

    /// <summary>D22: palette layer blend follows the louver, 0 = open layer, 1 = closed layer.</summary>
    public float PaletteBlend => 1f - LouverOpenness;

    /// <summary>Light amount to 受光位置: x = 1 - exp(-L x scale) (palette.light_scale).</summary>
    public float PaletteLightScale { get; set; } = 1f;

    /// <summary>How much texture luminance relative to its average moves 受光位置 (palette.texture_luma_weight).</summary>
    public float PaletteTextureLumaWeight { get; set; } = 0.5f;

    /// <summary>Scale of the D22 edge color mix (palette.edge_strength).</summary>
    public float PaletteEdgeStrength { get; set; } = 0.6f;

    /// <summary>
    /// Present tone map (present.tonemap): 0 = clamp (palette colors are final), 1 = Reinhard, 2 = shoulder (identity
    /// below <see cref="Shoulder"/>, smooth roll-off to 1 above it, so palette colors keep their value).
    /// </summary>
    public int Tonemap { get; set; }

    /// <summary>Channel value where the shoulder tone map starts rolling off (present.shoulder).</summary>
    public float Shoulder { get; set; } = 0.8f;

    /// <summary>
    /// Vignette strength 0..1 of the scene (post.vignette, 0 = none): the corners are multiplied by 1 - strength before the
    /// tone map. A <see cref="PostZone"/> around the camera replaces it (<see cref="PostZones"/>).
    /// </summary>
    public float PostVignette { get; set; }

    /// <summary>
    /// cluster.enabled (default on): the lighting pass walks only the lights, the decal pass only the decals of the pixel's
    /// cell in the shared <see cref="ClusterGrid"/>; off = every light and every decal on every pixel (same picture, for
    /// comparison).
    /// </summary>
    public bool ClusterEnabled { get; set; } = true;

    /// <summary>
    /// cull.enabled (default on): the GPU mesh cull (<see cref="MeshCullPass"/>) leaves out mesh instances whose bounding
    /// sphere is outside the frustum of the view they would be drawn in; off = every instance in every view (same
    /// picture, for comparison).
    /// </summary>
    public bool CullEnabled { get; set; } = true;

    /// <summary>
    /// cull.occlusion (default on, only with cull.enabled): two-phase occlusion of the mesh instances against the depth
    /// pyramid (previous frame's, then this frame's for the rejected ones); off = frustum only (same picture).
    /// </summary>
    public bool CullOcclusion { get; set; } = true;

    /// <summary>
    /// cull.backfaces (default on): the geometry pass leaves out the back faces of materials that are not double-sided
    /// (glTF doubleSided); off = both sides of everything, for comparison. Shadows always use both sides.
    /// </summary>
    public bool CullBackFaces { get; set; } = true;

    /// <summary>lod.*: levels of detail of the mesh instances.</summary>
    public MeshLodSettings Lod { get; set; } = new();

    /// <summary>cluster.near: view depth (m) where the first depth slice starts.</summary>
    public float ClusterNear { get; set; } = 0.1f;

    /// <summary>cluster.far: view depth (m) where the last depth slice starts to hold everything beyond.</summary>
    public float ClusterFar { get; set; } = 100f;

    /// <summary>Distance from the picture center where the vignette starts, in units of the half diagonal (post.vignette_inner).</summary>
    public float PostVignetteInner { get; set; } = 0.4f;

    /// <summary>Distance where the vignette reaches full strength (post.vignette_outer, above the inner one).</summary>
    public float PostVignetteOuter { get; set; } = 1f;

    /// <summary>Output dither in 8-bit steps (post.dither, 0 = off): static per-pixel noise of ± half this many steps against banding.</summary>
    public float PostDither { get; set; }

    /// <summary>Main light cascade count 1..4 (shadow.cascades).</summary>
    public int ShadowCascades { get; set; } = 4;

    /// <summary>Cascade shadow map edge in texels (shadow.size).</summary>
    public int ShadowSize { get; set; } = 2048;

    /// <summary>Practical split blend: 0 = uniform, 1 = logarithmic (shadow.split_lambda).</summary>
    public float ShadowSplitLambda { get; set; } = 0.7f;

    /// <summary>View distance covered by the cascades in meters (shadow.max_distance).</summary>
    public float ShadowMaxDistance { get; set; } = 40f;

    /// <summary>Pipeline constant depth bias (shadow.bias_const).</summary>
    public int ShadowBiasConst { get; set; } = 2;

    /// <summary>Pipeline slope-scaled depth bias (shadow.bias_slope).</summary>
    public float ShadowBiasSlope { get; set; } = 2f;

    /// <summary>Normal offset at cascade 0 in meters, scaled by texel size elsewhere (shadow.normal_offset).</summary>
    public float ShadowNormalOffset { get; set; } = 0.02f;

    /// <summary>Local light shadow map edge in texels (shadow.local_size).</summary>
    public int ShadowLocalSize { get; set; } = 1024;

    /// <summary>Layers in shadow.local: spot = 1, point = 6 (shadow.local_max_layers).</summary>
    public int ShadowLocalMaxLayers { get; set; } = 24;

    /// <summary>Far plane for local lights without a range (shadow.local_far).</summary>
    public float ShadowLocalFar { get; set; } = 20f;

    /// <summary>PCF kernel radius in texels (shadow.pcf_radius).</summary>
    public float ShadowPcfRadius { get; set; } = 1.5f;

    /// <summary>|N·L| width of the terminator band (shadow.terminator_width).</summary>
    public float ShadowTerminatorWidth { get; set; } = 0.15f;

    /// <summary>Louver cookie stripe period in texels of the 256x256 cookie (cookie.louver_period_px).</summary>
    public float CookieLouverPeriod { get; set; } = 32f;

    /// <summary>Open fraction of each louver period 0..1 (louver.openness).</summary>
    public float LouverOpenness { get; set; } = 0.6f;

    /// <summary>World size in meters covered by one cookie tile for directional lights (cookie.world_size).</summary>
    public float CookieWorldSize { get; set; } = 4f;

    /// <summary>Main light uses the louver cookie (light.main_cookie = 1).</summary>
    public bool MainCookie { get; set; }

    /// <summary>The probes are baked with and without the main light: a louver or an atmosphere profile can dim it without a new bake.</summary>
    public bool ProbeSunApart => MainCookie || AtmosphereFolder != NoAtmosphere;

    /// <summary>
    /// Louver height in world meters for the main light's cookie penumbra (cookie.source_y); 0 = top of the scene bounds.
    /// The light path from there to a point sets how much the louver stripes blur (light.sun_angle_deg).
    /// </summary>
    public float CookieSourceY { get; set; }

    /// <summary>Angular diameter of the main light in degrees (light.sun_angle_deg): PCSS penumbra and cookie blur.</summary>
    public float SunAngleDegrees { get; set; } = 1f;

    /// <summary>
    /// Edge softness 0..1 of the main light on surfaces (shadow.edge_softness): PCSS penumbra and louver cookie penumbra
    /// use the effective sun angle light.sun_angle_deg × 4 s² (0 = sharpest, 0.5 = physical, 1 = ×4).
    /// </summary>
    public float ShadowEdgeSoftness { get; set; } = 0.5f;

    /// <summary>
    /// Edge softness 0..1 of the main light in the froxel volume (vol.edge_softness): louver cookie penumbra and the
    /// jittered shadow lookup disc use light.sun_angle_deg × 4 s².
    /// </summary>
    public float VolEdgeSoftness { get; set; } = 0.5f;

    /// <summary>Stepping 0..1 of every surface palette row with ramp.steps &gt; 0 (palette.stepping): 0 = smooth, 1 = hard levels.</summary>
    public float PaletteStepping { get; set; }

    /// <summary>Level count of the surface stepping (palette.steps): 2..<see cref="MaxSteps"/>, 0 = each row's own ramp.steps.</summary>
    public int PaletteSteps { get; set; }

    /// <summary>Stepping 0..1 of the froxel sun in-scatter (vol.sun_stepping), applied in fog apply.</summary>
    public float VolSunStepping { get; set; }

    /// <summary>Level count of the sun in-scatter stepping (vol.sun_steps): 2..<see cref="MaxSteps"/>, 0 = ramp.steps of row vol_sun.</summary>
    public int VolSunSteps { get; set; }

    /// <summary>Stepping 0..1 of the froxel lamp in-scatter (vol.lamp_stepping), applied in fog apply.</summary>
    public float VolLampStepping { get; set; }

    /// <summary>Level count of the lamp in-scatter stepping (vol.lamp_steps): 2..<see cref="MaxSteps"/>, 0 = ramp.steps of row vol_lamp.</summary>
    public int VolLampSteps { get; set; }

    /// <summary>Main light soft shadows with contact hardening (shadow.pcss = 1); 0 = fixed PCF radius.</summary>
    public bool ShadowPcss { get; set; } = true;

    /// <summary>PCSS blocker search radius and largest PCF radius in texels (shadow.pcss_max_px).</summary>
    public float ShadowPcssMaxPx { get; set; } = 16f;

    /// <summary>Baked probe indirect light on (probe.enabled = 1); off = flat light.ambient only.</summary>
    public bool ProbeEnabled { get; set; }

    /// <summary>Probe grid spacing in meters (probe.spacing); grown automatically above <see cref="ProbeMaxCount"/>.</summary>
    public float ProbeSpacing { get; set; } = 1f;

    /// <summary>
    /// Coarsest probe spacing in meters (probe.max_spacing): above probe.spacing, probes away from geometry are baked only
    /// every 2 or 4 x probe.spacing (at most this far apart) and interpolated in between (<see cref="ProbeBricks"/>), on a
    /// grid aligned to the world origin. 0 or anything below 2 x probe.spacing = every probe is baked.
    /// </summary>
    public float ProbeMaxSpacing { get; set; }

    /// <summary>Probe count cap (probe.max_count); in a graded grid (<see cref="ProbeMaxSpacing"/>) it counts the baked ones.</summary>
    public int ProbeMaxCount { get; set; } = 200000;

    /// <summary>Rays per probe per bounce (probe.rays).</summary>
    public int ProbeRays { get; set; } = 256;

    /// <summary>Bake iterations (probe.bounces): 1 = light bounced once off directly lit surfaces, 2 = plus one more bounce.</summary>
    public int ProbeBounces { get; set; } = 2;

    /// <summary>
    /// Radiance of emissive surfaces per unit of their color luminance and of rays leaving the scene per unit of
    /// clear.color luminance (probe.sky_radiance), in the scene's physical units (before exposure).
    /// </summary>
    public float ProbeSkyRadiance { get; set; } = 1000f;

    /// <summary>Scale on material average color luminance used as bounce albedo, result capped at 0.95 (probe.albedo_scale).</summary>
    public float ProbeAlbedoScale { get; set; } = 1f;

    /// <summary>
    /// The probes follow the lights while the game runs instead of being baked again (probe.realtime, <see cref="RealtimeProbes"/>,
    /// in a streamed world <see cref="StreamedProbes"/>): 1 = always, 0 = never, not written (null) = a streamed world turns it
    /// on once it has something that changes (<see cref="GiWindow.IsWanted"/>), and a scene loaded whole leaves it off. The
    /// editor shows the bake. Off costs nothing.
    /// </summary>
    public bool? ProbeRealtime { get; set; }

    /// <summary>Rays per probe of <see cref="ProbeRealtime"/> (probe.realtime_rays); a streamed world takes <see cref="ProbeRays"/> (<see cref="GiWindow.Rays"/>).</summary>
    public int ProbeRealtimeRays { get; set; } = 128;

    /// <summary>Frames an update of <see cref="ProbeRealtime"/> is spread over, and again as many to glide to its result (probe.realtime_frames).</summary>
    public int ProbeRealtimeFrames { get; set; } = 8;

    /// <summary>Voxel size in meters that the rays of <see cref="ProbeRealtime"/> are traced in (probe.voxel_size); grown when it does not fit the GPU. A streamed world takes an eighth of <see cref="ProbeSpacing"/>.</summary>
    public float ProbeVoxelSize { get; set; } = 0.125f;

    /// <summary>Probe AO = share of rays that hit nothing within this radius in meters (probe.ao_radius).</summary>
    public float ProbeAoRadius { get; set; } = 1.5f;

    /// <summary>Runtime multiplier on the probe irradiance (probe.intensity); not part of the bake.</summary>
    public float ProbeIntensity { get; set; } = 1f;

    /// <summary>Sample point offset along the surface normal in meters (probe.normal_bias); not part of the bake.</summary>
    public float ProbeNormalBias { get; set; } = 0.3f;

    /// <summary>How much probe AO darkens 受光位置, 0..1 (probe.ao_strength); not part of the bake.</summary>
    public float ProbeAoStrength { get; set; } = 0.5f;

    /// <summary>Froxel volumetric fog on (fog.enabled = 1); off = no fog and no light shafts.</summary>
    public bool FogEnabled { get; set; }

    /// <summary>Uniform extinction per meter everywhere (fog.density).</summary>
    public float FogDensity { get; set; } = 0.02f;

    /// <summary>Extra extinction per meter of the height layer at <see cref="FogHeightBase"/> (fog.height_density).</summary>
    public float FogHeightDensity { get; set; } = 0.05f;

    /// <summary>World height where the height layer has <see cref="FogHeightDensity"/> (fog.height_base).</summary>
    public float FogHeightBase { get; set; }

    /// <summary>Height layer falloff per meter above the base (fog.height_falloff).</summary>
    public float FogHeightFalloff { get; set; } = 0.2f;

    /// <summary>Fog amount cap 0..1: transmittance never drops below 1 - fog.max (fog.max, P3).</summary>
    public float FogMax { get; set; } = 0.85f;

    /// <summary>Scattering share of the extinction, σ_s = σ_t x albedo (fog.albedo).</summary>
    public float FogAlbedo { get; set; } = 0.9f;

    /// <summary>Artistic multiplier on all in-scattered light (fog.inscatter_scale).</summary>
    public float FogInscatterScale { get; set; } = 1f;

    /// <summary>Multiplier on the probe mean radiance lighting the air (fog.ambient_scale).</summary>
    public float FogAmbientScale { get; set; } = 1f;

    /// <summary>In-scatter brightness to palette position for the hue lookup: x = 1 - exp(-L x scale) (fog.palette_scale).</summary>
    public float FogPaletteScale { get; set; } = 1f;

    /// <summary>Forward lobe g of the two-lobe Henyey-Greenstein phase (fog.phase_forward).</summary>
    public float FogPhaseForward { get; set; } = 0.6f;

    /// <summary>Back lobe g of the two-lobe Henyey-Greenstein phase (fog.phase_back).</summary>
    public float FogPhaseBack { get; set; } = -0.2f;

    /// <summary>Phase lobe blend: mix(HG(back), HG(forward), fog.phase_mix).</summary>
    public float FogPhaseMix { get; set; } = 0.8f;

    /// <summary>Froxel tile edge in pixels (froxel.tile_px); raised at run time when the grid would exceed the volume limits (<see cref="FroxelResources.EffectiveTilePx"/>).</summary>
    public int FroxelTilePx { get; set; } = 8;

    /// <summary>Froxel depth slices (froxel.slices), exponentially spaced between near and far.</summary>
    public int FroxelSlices { get; set; } = 128;

    /// <summary>Distance of the first slice in meters (froxel.near).</summary>
    public float FroxelNear { get; set; } = 0.3f;

    /// <summary>Distance of the last slice in meters (froxel.far); the background gets the fog up to here.</summary>
    public float FroxelFar { get; set; } = 80f;

    /// <summary>History weight of the froxel temporal accumulation, out = mix(current, history, temporal) (froxel.temporal).</summary>
    public float FroxelTemporal { get; set; } = 0.9f;

    /// <summary>Jittered inject dispatches averaged when the history is invalid (froxel.converge_frames, 1..<see cref="MaxConvergeFrames"/>).</summary>
    public int FroxelConvergeFrames { get; set; } = 16;

    /// <summary>Camera jump in meters that counts as a cut and drops the froxel history (froxel.cut_distance, >= <see cref="MinCutDistance"/>).</summary>
    public float FroxelCutDistance { get; set; } = 2f;

    /// <summary>Bloom on (bloom.enabled = 1).</summary>
    public bool BloomEnabled { get; set; } = true;

    /// <summary>Brightest channel above which a pixel feeds the bloom (bloom.threshold).</summary>
    public float BloomThreshold { get; set; } = 0.8f;

    /// <summary>Quadratic soft knee as a fraction of the threshold, 0..1 (bloom.knee).</summary>
    public float BloomKnee { get; set; } = 0.5f;

    /// <summary>Bloom added to the scene before tone mapping: c = scene + bloom x intensity (bloom.intensity).</summary>
    public float BloomIntensity { get; set; } = 0.12f;

    /// <summary>Bloom pyramid levels 1..<see cref="MaxBloomMips"/> (bloom.mips), level k at 1 / 2^(k+1) resolution.</summary>
    public int BloomMips { get; set; } = 6;

    /// <summary>
    /// 0 = the levels add up (default); above 0 each level is mixed with the wider ones by this share, as in Unity URP, which
    /// keeps the energy of the halo (bloom.scatter, 0..0.95; URP's 0..1 slider maps to 0.05..0.95).
    /// </summary>
    public float BloomScatter { get; set; }

    /// <summary>Linear color the added bloom is multiplied by (bloom.tint).</summary>
    public Vector3 BloomTint { get; set; } = Vector3.One;

    /// <summary>SMAA on the finished picture (smaa.enabled), for scenes that do without TAA.</summary>
    public bool SmaaEnabled { get; set; }

    /// <summary>Emissive pixels (sky openings, lamp shades) feed the bloom x this gain (bloom.emissive_gain); display color unchanged.</summary>
    public float BloomEmissiveGain { get; set; } = 2f;

    /// <summary>
    /// Temporal anti-aliasing (taa.enabled = 1): Halton-jittered projection, per-frame IGN, history resolve between fog
    /// apply and bloom. Off = no jitter, static IGN, the Taa pass copies (output identical to a renderer without TAA).
    /// </summary>
    public bool TaaEnabled { get; set; }

    /// <summary>History share of a converged pixel, 0..0.99 (taa.feedback): blend alpha = max(1 - feedback, 1 / (n + 1)).</summary>
    public float TaaFeedback { get; set; } = 0.9f;

    /// <summary>Neighborhood clip box = mean ± gamma × standard deviation in YCoCg (taa.clip_gamma); smaller = less ghosting, more flicker.</summary>
    public float TaaClipGamma { get; set; } = 1f;

    /// <summary>CAS-style sharpen after the resolve, 0..1 (taa.sharpen, 0 = off); the history keeps the unsharpened result.</summary>
    public float TaaSharpen { get; set; } = 0.2f;

    /// <summary>Length of the Halton(2, 3) jitter cycle in frames (taa.jitter_samples).</summary>
    public int TaaJitterSamples { get; set; } = 16;

    /// <summary>Headless renders with TAA run at least this many frames at the first camera pose (taa.converge_frames).</summary>
    public int TaaConvergeFrames { get; set; } = 16;

    /// <summary>wind.direction_deg: horizontal wind direction, degrees from world +X toward +Z (dressing foliage).</summary>
    public float WindDirectionDegrees { get; set; } = 30f;

    /// <summary>wind.strength: sway in meters of a foliage vertex with weight 1 and material wind 1 (0 = still).</summary>
    public float WindStrength { get; set; } = 0.06f;

    /// <summary>wind.speed: sway angular speed in rad/s.</summary>
    public float WindSpeed { get; set; } = 1.6f;

    /// <summary>decal.row_r / row_g / row_b: palette rows painted by the decal channels ("none" = channel off).</summary>
    public string DecalRowR { get; set; } = "moss";

    public string DecalRowG { get; set; } = "rust";

    public string DecalRowB { get; set; } = "dust";

    /// <summary>
    /// ambient.row: palette row whose hue (at the pixel's 受光位置) colors the indirect light of lit materials (D35;
    /// "none" = white). A profile of <see cref="Atmosphere"/> can name another.
    /// </summary>
    public string AmbientRow { get; set; } = MaterialEntry.NoRow;

    /// <summary>Value of scene.atmosphere for a scene that looks the same in every weather.</summary>
    public const string NoAtmosphere = "none";

    /// <summary>scene.atmosphere: folder of the atmosphere profiles (.atmos, D24), relative to the .params, or "none".</summary>
    public string AtmosphereFolder { get; set; } = NoAtmosphere;

    /// <summary>The profiles of <see cref="AtmosphereFolder"/> (<see cref="AtmosphereSource"/>); null = the values here hold in every weather.</summary>
    public AtmosphereSet? Atmosphere { get; set; }

    /// <summary>day.hour: time of day shown without a simulation, and the one a play session starts at (docs/昼夜系统.md).</summary>
    public float DayHour { get; set; } = 12f;

    /// <summary>day.flow = 0: a play session starts with the clock standing still.</summary>
    public bool IsDayHeld { get; set; }

    /// <summary>Dawn and dusk, the same as in the simulation (day.rates.* of weather.params, set by the host).</summary>
    public DayTimes DayTimes { get; set; } = DayTimes.Default;

    /// <summary>decal.dark_strength: how far decal channel a (soot, wet stains) lowers 受光位置 (0..1).</summary>
    public float DecalDarkStrength { get; set; } = 0.6f;

    /// <summary>foliage.translucency: extra light of foliage cards looking toward a light behind them.</summary>
    public float FoliageTranslucency { get; set; } = 0.6f;

    /// <summary>
    /// Screen-space contact shadows of the main light on (shadow.contact.enabled = 1). Off by default: grass and foliage
    /// cards are not excluded yet and look wrong with it (docs/渲染收尾.md 第 5 节); 0 = pass skipped, factor 1.
    /// </summary>
    public bool ContactShadowEnabled { get; set; }

    /// <summary>
    /// Contact shadow march length toward the light in meters (shadow.contact.length), clamped to
    /// [<see cref="ContactShadowLengthMin"/>, <see cref="ContactShadowLengthMax"/>]; design range 0.1–0.3.
    /// </summary>
    public float ContactShadowLength { get; set; } = 0.2f;

    /// <summary>Contact shadow depth steps per pixel (shadow.contact.steps), clamped to [<see cref="ContactShadowStepsMin"/>, <see cref="ContactShadowStepsMax"/>]; design range 8–16.</summary>
    public int ContactShadowSteps { get; set; } = 12;

    public const float ContactShadowLengthMin = 0.02f;
    public const float ContactShadowLengthMax = 1f;
    public const int ContactShadowStepsMin = 4;
    public const int ContactShadowStepsMax = 32;

    /// <summary>GPU-driven instances, grass and shallow water (S5): gpu_driven.*, grass.*, water.* keys.</summary>
    public GpuDrivenSettings GpuDriven { get; } = new();

    /// <summary>rain.*: rain wetness look, the fixed weather state and the rain map keys (docs/雨淋潮湿.md).</summary>
    public RainSettings Rain { get; } = new();

    /// <summary>sheet.*: look of the scene's grass sheet (docs/草浪.md).</summary>
    public GrassSheetSettings Sheet { get; } = new();

    /// <summary>hatch.*: pen strokes on materials with hatch = 1.</summary>
    public HatchSettings Hatch { get; } = new();

    /// <summary>outline.*: thin lines where the depth jumps, plants and props apart from the rest (on by default).</summary>
    public OutlineSettings Outline { get; } = new();

    /// <summary>
    /// D22 small-radius AO radius in meters (ao.radius). The design limit is <see cref="AoRadiusDesignLimit"/> (above it
    /// the effect overlaps the probe AO); values up to <see cref="AoRadiusMax"/> are accepted with a log note.
    /// </summary>
    public float AoRadius { get; set; } = 0.25f;

    /// <summary>D22 small-radius AO strength 0..1 (ao.strength): small AO = mix(1, GTAO visibility, strength × material ao_small); 0 = pass skipped.</summary>
    public float AoStrength { get; set; } = 1f;

    /// <summary>D22 small-radius AO depth samples per pixel (ao.samples): 6, 8 or 12 (others round to the nearest; <see cref="AoMath.SliceSteps"/>).</summary>
    public int AoSamples { get; set; } = 8;

    /// <summary>D22 share of the AO that also darkens direct light, 0..1 (ao.direct): 0 = AO only on indirect light.</summary>
    public float AoDirect { get; set; }

    /// <summary>D22 creature capsule occlusion of the indirect light on (ao.capsule.enabled = 1).</summary>
    public bool AoCapsuleEnabled { get; set; } = true;

    /// <summary>D22 capsule occlusion strength 0..1 (ao.capsule.strength): visibility = Π (1 - strength × occlusion_i).</summary>
    public float AoCapsuleStrength { get; set; } = 1f;

    /// <summary>ao.radius above which the small AO overlaps the probe AO (D22: probes cover 1 m and up, SSAO 0.3 m and below).</summary>
    public const float AoRadiusDesignLimit = 0.3f;

    /// <summary>Largest accepted ao.radius.</summary>
    public const float AoRadiusMax = 1f;

    /// <summary>wet.darken: how far material wetness 1 lowers 受光位置 (D23 wet surfaces, 0..1).</summary>
    public float WetDarken { get; set; } = 0.35f;

    /// <summary>wet.sheen: main light highlight strength of wet surfaces (x light intensity x exposure x wetness).</summary>
    public float WetSheen { get; set; } = 0.02f;

    /// <summary>Range of camera.fov_deg (vertical field of view in degrees).</summary>
    public const float MinFovDegrees = 1f;

    public const float MaxFovDegrees = 179f;

    public const int MaxBloomMips = 8;

    /// <summary>Largest palette.steps / vol.*_steps (palette rows allow up to 255 ramp steps).</summary>
    public const int MaxSteps = 255;

    public const int MaxTaaFrames = 256;

    public const int MaxConvergeFrames = 32;

    /// <summary>Smallest froxel.cut_distance (meters): a smaller one would drop the history on ordinary camera motion.</summary>
    public const float MinCutDistance = 0.1f;

    public DebugView DebugView { get; set; }

    /// <summary>
    /// TAA may run in this debug view: always without one, and in the D22 AO breakdown and contact shadow views, whose per-frame noise TAA
    /// converges like in the normal image.
    /// </summary>
    public bool TaaAllowedInView => DebugView is DebugView.None or DebugView.AoProbe or DebugView.AoSmall or DebugView.AoCapsule or DebugView.Ao or DebugView.ContactShadow;

    /// <summary>
    /// The clock of a scene: day.hour = 0 to 24 (null = not in the file: noon) and day.flow = 0|1, whether it goes on in play
    /// (default 1).
    /// </summary>
    public static (float? Hour, bool IsHeld) ReadDay(ParamFile file)
    {
        float? hour = null;
        if (file.TryGetFloat("day.hour", out var found) && float.IsFinite(found))
            hour = Math.Clamp(found, 0f, DayTimes.Hours);
        return (hour, file.GetFloat("day.flow", 1f) < 0.5f);
    }

    /// <summary>A snapshot that later <see cref="Apply"/> calls do not change (background bake).</summary>
    public RenderSettings Copy() => (RenderSettings)MemberwiseClone();

    /// <param name="log">Receives a note for unknown values (null = silent).</param>
    public void Apply(ParamFile file, TextWriter? log = null)
    {
        CameraSpeed = Finite(file, "camera.speed", CameraSpeed);
        CameraSensitivity = Finite(file, "camera.sensitivity", CameraSensitivity);
        // Outside (0, 180) the projection matrix cannot be built (Matrix4x4.CreatePerspectiveFieldOfView throws).
        FovDegrees = Math.Clamp(Finite(file, "camera.fov_deg", FovDegrees), MinFovDegrees, MaxFovDegrees);
        Exposure = Finite(file, "light.exposure", Exposure);
        Ambient = Finite(file, "light.ambient", Ambient);
        ClearColor = Finite(file, "clear.color", ClearColor);
        if (file.TryGetString("scene.palette_open", out var paletteOpen))
            PaletteOpen = paletteOpen;
        if (file.TryGetString("scene.palette_closed", out var paletteClosed))
            PaletteClosed = paletteClosed;
        PaletteLightScale = MathF.Max(Finite(file, "palette.light_scale", PaletteLightScale), 0f);
        PaletteTextureLumaWeight = Math.Clamp(Finite(file, "palette.texture_luma_weight", PaletteTextureLumaWeight), 0f, 1f);
        PaletteEdgeStrength = Math.Clamp(Finite(file, "palette.edge_strength", PaletteEdgeStrength), 0f, 1f);
        Tonemap = Math.Clamp((int)MathF.Round(Finite(file, "present.tonemap", Tonemap)), 0, 2);
        Shoulder = Math.Clamp(Finite(file, "present.shoulder", Shoulder), 0f, 0.99f);
        ClusterEnabled = Finite(file, "cluster.enabled", ClusterEnabled ? 1f : 0f) >= 0.5f;
        CullEnabled = Finite(file, "cull.enabled", CullEnabled ? 1f : 0f) >= 0.5f;
        CullOcclusion = Finite(file, "cull.occlusion", CullOcclusion ? 1f : 0f) >= 0.5f;
        CullBackFaces = Finite(file, "cull.backfaces", CullBackFaces ? 1f : 0f) >= 0.5f;
        Lod = Lod.With(file);
        ClusterNear = Math.Clamp(Finite(file, "cluster.near", ClusterNear), 0.01f, 10f);
        ClusterFar = Math.Clamp(Finite(file, "cluster.far", ClusterFar), ClusterNear * 2f, 10000f);
        PostVignette = Math.Clamp(Finite(file, "post.vignette", PostVignette), 0f, 1f);
        PostVignetteInner = Math.Clamp(Finite(file, "post.vignette_inner", PostVignetteInner), 0f, 2f);
        PostVignetteOuter = Math.Clamp(Finite(file, "post.vignette_outer", PostVignetteOuter), PostVignetteInner + 0.01f, 4f);
        PostDither = Math.Clamp(Finite(file, "post.dither", PostDither), 0f, 4f);
        ShadowCascades = Math.Clamp((int)Finite(file, "shadow.cascades", ShadowCascades), 1, ShadowUniforms.MaxCascades);
        ShadowSize = Math.Clamp((int)Finite(file, "shadow.size", ShadowSize), 64, 8192);
        ShadowSplitLambda = Math.Clamp(Finite(file, "shadow.split_lambda", ShadowSplitLambda), 0f, 1f);
        ShadowMaxDistance = MathF.Max(Finite(file, "shadow.max_distance", ShadowMaxDistance), 0.5f);
        ShadowBiasConst = (int)Finite(file, "shadow.bias_const", ShadowBiasConst);
        ShadowBiasSlope = Finite(file, "shadow.bias_slope", ShadowBiasSlope);
        ShadowNormalOffset = Finite(file, "shadow.normal_offset", ShadowNormalOffset);
        ShadowLocalSize = Math.Clamp((int)Finite(file, "shadow.local_size", ShadowLocalSize), 64, 8192);
        ShadowLocalMaxLayers = Math.Clamp((int)Finite(file, "shadow.local_max_layers", ShadowLocalMaxLayers), 1, ShadowSetup.MaxLocalLayers);
        ShadowLocalFar = MathF.Max(Finite(file, "shadow.local_far", ShadowLocalFar), 0.1f);
        ShadowPcfRadius = MathF.Max(Finite(file, "shadow.pcf_radius", ShadowPcfRadius), 0f);
        ShadowTerminatorWidth = MathF.Max(Finite(file, "shadow.terminator_width", ShadowTerminatorWidth), 1e-4f);
        CookieLouverPeriod = Math.Clamp(Finite(file, "cookie.louver_period_px", CookieLouverPeriod), 2f, Cookies.Size);
        LouverOpenness = Math.Clamp(Finite(file, "louver.openness", LouverOpenness), 0f, 1f);
        CookieWorldSize = MathF.Max(Finite(file, "cookie.world_size", CookieWorldSize), 0.01f);
        MainCookie = Finite(file, "light.main_cookie", MainCookie ? 1f : 0f) >= 0.5f;
        CookieSourceY = Finite(file, "cookie.source_y", CookieSourceY);
        SunAngleDegrees = Math.Clamp(Finite(file, "light.sun_angle_deg", SunAngleDegrees), 0f, 20f);
        ShadowPcss = Finite(file, "shadow.pcss", ShadowPcss ? 1f : 0f) >= 0.5f;
        ShadowPcssMaxPx = Math.Clamp(Finite(file, "shadow.pcss_max_px", ShadowPcssMaxPx), 1f, 64f);
        ShadowEdgeSoftness = Math.Clamp(Finite(file, "shadow.edge_softness", ShadowEdgeSoftness), 0f, 1f);
        VolEdgeSoftness = Math.Clamp(Finite(file, "vol.edge_softness", VolEdgeSoftness), 0f, 1f);
        PaletteStepping = Math.Clamp(Finite(file, "palette.stepping", PaletteStepping), 0f, 1f);
        PaletteSteps = ParseSteps(file, "palette.steps", PaletteSteps);
        VolSunStepping = Math.Clamp(Finite(file, "vol.sun_stepping", VolSunStepping), 0f, 1f);
        VolSunSteps = ParseSteps(file, "vol.sun_steps", VolSunSteps);
        VolLampStepping = Math.Clamp(Finite(file, "vol.lamp_stepping", VolLampStepping), 0f, 1f);
        VolLampSteps = ParseSteps(file, "vol.lamp_steps", VolLampSteps);
        ProbeEnabled = Finite(file, "probe.enabled", ProbeEnabled ? 1f : 0f) >= 0.5f;
        ProbeSpacing = Math.Clamp(Finite(file, "probe.spacing", ProbeSpacing), 0.1f, 100f);
        ProbeMaxSpacing = Math.Clamp(Finite(file, "probe.max_spacing", ProbeMaxSpacing), 0f, 400f);
        ProbeMaxCount = Math.Clamp((int)Finite(file, "probe.max_count", ProbeMaxCount), 8, 4_000_000);
        ProbeRays = Math.Clamp((int)Finite(file, "probe.rays", ProbeRays), 16, 4096);
        ProbeBounces = Math.Clamp((int)Finite(file, "probe.bounces", ProbeBounces), 1, 8);
        ProbeSkyRadiance = MathF.Max(Finite(file, "probe.sky_radiance", ProbeSkyRadiance), 0f);
        ProbeAlbedoScale = MathF.Max(Finite(file, "probe.albedo_scale", ProbeAlbedoScale), 0f);
        if (file.TryGetFloat("probe.realtime", out var realtime) && float.IsFinite(realtime))
            ProbeRealtime = realtime >= 0.5f;
        ProbeRealtimeRays = Math.Clamp((int)Finite(file, "probe.realtime_rays", ProbeRealtimeRays), 16, 4096);
        ProbeRealtimeFrames = Math.Clamp((int)Finite(file, "probe.realtime_frames", ProbeRealtimeFrames), 1, 120);
        ProbeVoxelSize = Math.Clamp(Finite(file, "probe.voxel_size", ProbeVoxelSize), 0.05f, 2f);
        ProbeAoRadius = MathF.Max(Finite(file, "probe.ao_radius", ProbeAoRadius), 0.01f);
        ProbeIntensity = MathF.Max(Finite(file, "probe.intensity", ProbeIntensity), 0f);
        ProbeNormalBias = MathF.Max(Finite(file, "probe.normal_bias", ProbeNormalBias), 0f);
        ProbeAoStrength = Math.Clamp(Finite(file, "probe.ao_strength", ProbeAoStrength), 0f, 1f);
        FogEnabled = Finite(file, "fog.enabled", FogEnabled ? 1f : 0f) >= 0.5f;
        FogDensity = MathF.Max(Finite(file, "fog.density", FogDensity), 0f);
        FogHeightDensity = MathF.Max(Finite(file, "fog.height_density", FogHeightDensity), 0f);
        FogHeightBase = Finite(file, "fog.height_base", FogHeightBase);
        FogHeightFalloff = MathF.Max(Finite(file, "fog.height_falloff", FogHeightFalloff), 0f);
        FogMax = Math.Clamp(Finite(file, "fog.max", FogMax), 0f, 1f);
        FogAlbedo = Math.Clamp(Finite(file, "fog.albedo", FogAlbedo), 0f, 1f);
        FogInscatterScale = MathF.Max(Finite(file, "fog.inscatter_scale", FogInscatterScale), 0f);
        FogAmbientScale = MathF.Max(Finite(file, "fog.ambient_scale", FogAmbientScale), 0f);
        FogPaletteScale = MathF.Max(Finite(file, "fog.palette_scale", FogPaletteScale), 0f);
        FogPhaseForward = Math.Clamp(Finite(file, "fog.phase_forward", FogPhaseForward), -0.95f, 0.95f);
        FogPhaseBack = Math.Clamp(Finite(file, "fog.phase_back", FogPhaseBack), -0.95f, 0.95f);
        FogPhaseMix = Math.Clamp(Finite(file, "fog.phase_mix", FogPhaseMix), 0f, 1f);
        FroxelTilePx = Math.Clamp((int)Finite(file, "froxel.tile_px", FroxelTilePx), 2, 64);
        FroxelSlices = Math.Clamp((int)Finite(file, "froxel.slices", FroxelSlices), 8, 512);
        FroxelNear = Math.Clamp(Finite(file, "froxel.near", FroxelNear), 0.01f, 100f);
        FroxelFar = MathF.Max(Finite(file, "froxel.far", FroxelFar), FroxelNear * 1.01f);
        FroxelTemporal = Math.Clamp(Finite(file, "froxel.temporal", FroxelTemporal), 0f, 0.99f);
        FroxelConvergeFrames = Math.Clamp((int)Finite(file, "froxel.converge_frames", FroxelConvergeFrames), 1, MaxConvergeFrames);
        FroxelCutDistance = MathF.Max(Finite(file, "froxel.cut_distance", FroxelCutDistance), MinCutDistance);
        BloomEnabled = Finite(file, "bloom.enabled", BloomEnabled ? 1f : 0f) >= 0.5f;
        BloomThreshold = MathF.Max(Finite(file, "bloom.threshold", BloomThreshold), 0f);
        BloomKnee = Math.Clamp(Finite(file, "bloom.knee", BloomKnee), 0f, 1f);
        BloomIntensity = MathF.Max(Finite(file, "bloom.intensity", BloomIntensity), 0f);
        BloomMips = Math.Clamp((int)Finite(file, "bloom.mips", BloomMips), 1, MaxBloomMips);
        BloomScatter = Math.Clamp(Finite(file, "bloom.scatter", BloomScatter), 0f, 0.95f);
        BloomTint = Vector3.Max(file.GetVec3("bloom.tint", BloomTint), Vector3.Zero);
        SmaaEnabled = Finite(file, "smaa.enabled", SmaaEnabled ? 1f : 0f) >= 0.5f;
        BloomEmissiveGain = MathF.Max(Finite(file, "bloom.emissive_gain", BloomEmissiveGain), 0f);
        TaaEnabled = Finite(file, "taa.enabled", TaaEnabled ? 1f : 0f) >= 0.5f;
        TaaFeedback = Math.Clamp(Finite(file, "taa.feedback", TaaFeedback), 0f, 0.99f);
        TaaClipGamma = Math.Clamp(Finite(file, "taa.clip_gamma", TaaClipGamma), 0.1f, 10f);
        TaaSharpen = Math.Clamp(Finite(file, "taa.sharpen", TaaSharpen), 0f, 1f);
        TaaJitterSamples = Math.Clamp((int)Finite(file, "taa.jitter_samples", TaaJitterSamples), 1, MaxTaaFrames);
        TaaConvergeFrames = Math.Clamp((int)Finite(file, "taa.converge_frames", TaaConvergeFrames), 1, MaxTaaFrames);
        WindDirectionDegrees = Finite(file, "wind.direction_deg", WindDirectionDegrees);
        WindStrength = MathF.Max(Finite(file, "wind.strength", WindStrength), 0f);
        WindSpeed = MathF.Max(Finite(file, "wind.speed", WindSpeed), 0f);
        if (file.TryGetString("decal.row_r", out var decalRowR))
            DecalRowR = decalRowR;
        if (file.TryGetString("decal.row_g", out var decalRowG))
            DecalRowG = decalRowG;
        if (file.TryGetString("decal.row_b", out var decalRowB))
            DecalRowB = decalRowB;
        if (file.TryGetString("ambient.row", out var ambientRow))
            AmbientRow = ambientRow;
        if (file.TryGetString("scene.atmosphere", out var atmosphere))
            AtmosphereFolder = atmosphere;
        var day = ReadDay(file);
        DayHour = day.Hour ?? DayHour;
        IsDayHeld = file.TryGetString("day.flow", out _) ? day.IsHeld : IsDayHeld;
        DecalDarkStrength = Math.Clamp(Finite(file, "decal.dark_strength", DecalDarkStrength), 0f, 1f);
        FoliageTranslucency = MathF.Max(Finite(file, "foliage.translucency", FoliageTranslucency), 0f);
        AoRadius = Math.Clamp(Finite(file, "ao.radius", AoRadius), 0.01f, AoRadiusMax);
        if (AoRadius > AoRadiusDesignLimit)
            log?.WriteLine($"params: ao.radius {AoRadius} is above {AoRadiusDesignLimit} m and overlaps the probe AO (D22)");
        AoStrength = Math.Clamp(Finite(file, "ao.strength", AoStrength), 0f, 1f);
        AoSamples = AoMath.NearestSampleCount((int)MathF.Round(Finite(file, "ao.samples", AoSamples)));
        AoDirect = Math.Clamp(Finite(file, "ao.direct", AoDirect), 0f, 1f);
        AoCapsuleEnabled = Finite(file, "ao.capsule.enabled", AoCapsuleEnabled ? 1f : 0f) >= 0.5f;
        AoCapsuleStrength = Math.Clamp(Finite(file, "ao.capsule.strength", AoCapsuleStrength), 0f, 1f);
        ContactShadowEnabled = Finite(file, "shadow.contact.enabled", ContactShadowEnabled ? 1f : 0f) >= 0.5f;
        ContactShadowLength = Math.Clamp(Finite(file, "shadow.contact.length", ContactShadowLength), ContactShadowLengthMin, ContactShadowLengthMax);
        ContactShadowSteps = Math.Clamp((int)MathF.Round(Finite(file, "shadow.contact.steps", ContactShadowSteps)), ContactShadowStepsMin, ContactShadowStepsMax);
        WetDarken = Math.Clamp(Finite(file, "wet.darken", WetDarken), 0f, 1f);
        WetSheen = MathF.Max(Finite(file, "wet.sheen", WetSheen), 0f);
        if (file.TryGetString("debug.view", out var view))
            DebugView = ParseDebugView(view, log);
        GpuDriven.Apply(file);
        Rain.Apply(file);
        Sheet.Apply(file, log);
        Hatch.Apply(file);
        Outline.Apply(file);
    }

    // A value that is not a finite number (nan, inf) keeps the fallback: no clamp below stops a NaN.
    private static float Finite(ParamFile file, string key, float fallback)
    {
        var value = file.GetFloat(key, fallback);
        return float.IsFinite(value) ? value : fallback;
    }

    private static Vector3 Finite(ParamFile file, string key, Vector3 fallback)
    {
        var value = file.GetVec3(key, fallback);
        return float.IsFinite(value.X + value.Y + value.Z) ? value : fallback;
    }

    /// <summary>Level count key: rounded, below 2 = 0 (use the palette row's ramp.steps), at most <see cref="MaxSteps"/>.</summary>
    private static int ParseSteps(ParamFile file, string key, int fallback)
    {
        var steps = (int)MathF.Round(Finite(file, key, fallback));
        if (steps < 2)
            return 0;
        return Math.Min(steps, MaxSteps);
    }

    private DebugView ParseDebugView(string value, TextWriter? log)
    {
        switch (value)
        {
            case "none":
                return DebugView.None;
            case "shadow":
                return DebugView.Shadow;
            case "cascade":
                return DebugView.Cascade;
            case "cookie":
                return DebugView.Cookie;
            case "light_pos":
                return DebugView.LightPos;
            case "row":
                return DebugView.Row;
            case "t":
                return DebugView.T;
            case "fog":
                return DebugView.Fog;
            case "volumetric":
                return DebugView.Volumetric;
            case "indirect":
                return DebugView.Indirect;
            case "probe_ao":
                return DebugView.ProbeAo;
            case "probe_validity":
                return DebugView.ProbeValidity;
            case "ao_probe":
                return DebugView.AoProbe;
            case "ao_small":
                return DebugView.AoSmall;
            case "ao_capsule":
                return DebugView.AoCapsule;
            case "ao":
                return DebugView.Ao;
            case "rain":
                return DebugView.Rain;
            case "vignette":
                return DebugView.Vignette;
            case "moisture":
                return DebugView.Moisture;
            case "cluster_lights":
                return DebugView.ClusterLights;
            case "cluster_decals":
                return DebugView.ClusterDecals;
            case "contact_shadow":
                return DebugView.ContactShadow;
            case "probe_levels":
                return DebugView.ProbeLevels;
            case "probe_blocked":
                return DebugView.ProbeBlocked;
            case "palette_region":
                return DebugView.PaletteRegion;
            case "hatch":
                return DebugView.Hatch;
            case "lod":
                return DebugView.Lod;
            case "transmission":
                return DebugView.Transmission;
            default:
                log?.WriteLine($"params: debug.view '{value}' is not none|shadow|cascade|cookie|light_pos|row|t|fog|volumetric|indirect|probe_ao|probe_validity|ao_probe|ao_small|ao_capsule|ao|rain|vignette|moisture|cluster_lights|cluster_decals|contact_shadow|probe_levels|probe_blocked|palette_region|hatch|lod|transmission; keeping {DebugView}");
                return DebugView;
        }
    }
}
