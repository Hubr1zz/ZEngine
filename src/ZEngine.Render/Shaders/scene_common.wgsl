// Shared by the passes after the G-buffer (lighting, froxel inject / integrate, fog apply, bloom): light / palette /
// shadow structs, the scene bind group (group 0, built by SceneBindings.cs), OKLab, palette lookup and ramp, shadow-map
// projection, cookies (louver penumbra), probe sampling, phase function, froxel slice mapping. Prepended after
// common.wgsl. Mirrors Gpu/GpuTypes.cs, ZEngine.Core.OkLab, FogMath.cs, FroxelMath.cs and Probes/ProbeVolume.cs.

struct Light {
    position: vec3f,
    kind: u32,                    // 0 directional, 1 point, 2 spot
    direction: vec3f,             // direction the light travels
    range: f32,                   // 0 = infinite
    color: vec3f,
    intensity: f32,               // glTF units: candela (point/spot), lux (directional)
    inner_cos: f32,
    outer_cos: f32,
    cookie_layer: u32,            // light.cookies layer, 0 = white (no cookie)
    cookie_scale: f32,            // directional: 1 / cookie.world_size
    shadow_layer: u32,            // first shadow.local layer (point: +X,-X,+Y,-Y,+Z,-Z)
    shadowed: u32,                // 0 = no shadow map this frame
    shadow_texel_per_meter: f32,  // local lights: texel world size at 1 m
    tint: f32,                    // D22 dye strength, 0 = only moves 受光位置
    vol_intensity: f32,           // light.<name>.vol_intensity: volumetric strength multiplier
    vol_range: f32,               // light.<name>.vol_range: volumetric range (point/spot), 0 = range
    size: f32,                    // radius of the glowing body, 0 = a point
    _pad0: u32,
}

struct PaletteRow {
    edge: vec3f,                  // D22 edge color, OKLab
    dither: f32,                  // ramp seam dither width (受光位置 units)
    steps: u32,                   // 0 = soft ramp, n = n levels
    defined: u32,
    _pad0: u32,
    _pad1: u32,
    ink: vec3f,                   // color of the hatching lines, OKLab (hatch.wgsl)
    _pad2: u32,
}

struct Shadow {
    cascade_view_proj: array<mat4x4f, 4>,
    cascade_far: vec4f,           // view depth where each cascade ends
    cascade_texel: vec4f,         // world texel size per cascade
    camera_forward: vec3f,
    cascade_count: u32,
    light_rotation: mat4x4f,      // main light: world -> light space rotation (cookie uv)
    main_light: u32,              // index of the cascaded directional light, 0xFFFFFFFF = none
    debug_view: u32,              // 0 none, 1 shadow, 2 cascade, 3 cookie, 4 light_pos, 5 row, 6 t, 7 fog, 8 volumetric,
                                  // 9 indirect, 10 probe_ao, 11 probe_validity, 12 ao_probe, 13 ao_small, 14 ao_capsule, 15 ao,
                                  // 16 rain, 17 vignette, 18 moisture, 19 cluster_lights, 20 cluster_decals, 21 contact_shadow, 22 probe_levels,
                                  // 23 probe_blocked, 24 palette_region, 25 hatch, 26 lod
    pcf_radius: f32,              // texels
    offset_per_texel: f32,        // normal offset = offset_per_texel × texel world size
    terminator_width: f32,
    cascade_size: f32,
    local_size: f32,
    max_distance: f32,
    cascade_depth_range: vec4f,   // meters per unit of shadow-map depth, per cascade
    sun_tan: f32,                 // 2 tan(angle_eff / 2), angle_eff = light.sun_angle_deg x 4 shadow.edge_softness²
    pcss: u32,                    // shadow.pcss
    pcss_max_px: f32,             // shadow.pcss_max_px: blocker search radius / largest PCF radius in texels
    cookie_source_y: f32,         // cookie.source_y (0 resolved to the scene top on the CPU)
}

// Probe grid (ProbeUniforms in GpuTypes.cs): probe (x, y, z) at origin + (x, y, z) × spacing, its texel at (x, y, z) & wrap.
// low..high are there: the grid of a whole scene, or the loaded part of the window of a streamed world.
struct Probe {
    origin: vec3f,
    spacing: f32,
    low: vec3i,
    enabled: u32,                 // 0 = no grid: light.ambient only
    high: vec3i,
    sky_radiance: f32,            // factor of the sky coefficients
    wrap: vec3i,
    closed_offset: i32,           // z texels from the open to the closed louver coefficients, 0 = the same
    intensity: f32,               // probe.intensity
    normal_bias: f32,             // probe.normal_bias (meters)
    ao_strength: f32,             // probe.ao_strength
    fade: f32,                    // 1 / probes over which a window fades out at its edge, 0 = clamps to the edge
    sky_offset: i32,              // z texels from the open louver coefficients to the sky's
    closed_share: f32,            // how much of the closed coefficients is in the light now: louver x strength of the sun
    _pad0: i32,
    _pad1: i32,
}

// fog.*, froxel.* and bloom.* parameters (FogUniforms in GpuTypes.cs).
struct Fog {
    prev_view_proj: mat4x4f,      // previous frame (froxel history reprojection)
    prev_camera_pos: vec3f,
    enabled: u32,                 // fog.enabled
    density: f32,                 // fog.density: uniform extinction per meter
    height_density: f32,          // fog.height_density: extra extinction at height_base
    height_base: f32,
    height_falloff: f32,
    max_fog: f32,                 // fog.max (P3 cap: T >= 1 - max)
    albedo: f32,                  // fog.albedo: sigma_s = sigma_t x albedo
    inscatter_scale: f32,
    ambient_scale: f32,
    palette_scale: f32,           // hue lookup x = 1 - exp(-L x palette_scale)
    phase_forward: f32,           // two-lobe Henyey-Greenstein g values and blend
    phase_back: f32,
    phase_mix: f32,
    fog_row: u32,                 // palette rows "fog" / "vol_sun" / "vol_lamp", NO_ROW = white
    sun_row: u32,
    lamp_row: u32,
    slices: u32,                  // froxel grid depth
    grid_x: u32,                  // froxel grid width / height
    grid_y: u32,
    tile_px: f32,
    near: f32,                    // froxel.near / froxel.far, slice k ends at near x (far / near)^((k + 1) / slices)
    far: f32,
    log_ratio: f32,               // ln(far / near)
    cookie_period: f32,           // louver period / open width in cookie texels
    cookie_open: f32,
    bloom_threshold: f32,
    bloom_knee: f32,              // soft knee width (threshold x bloom.knee)
    bloom_emissive_gain: f32,
    bloom_mips: u32,
    vol_sun_tan: f32,             // 2 tan(angle_eff / 2), angle_eff = light.sun_angle_deg x 4 vol.edge_softness²
    sun_stepping: f32,            // vol.sun_stepping / vol.sun_steps (0 = ramp.steps of row vol_sun)
    sun_steps: u32,
    lamp_stepping: f32,           // vol.lamp_stepping / vol.lamp_steps (0 = ramp.steps of row vol_lamp)
    lamp_steps: u32,
    _pad0: u32,
    _pad1: u32,
    _pad2: u32,
    bloom_tint: vec3f,            // color of the added bloom
    bloom_scatter: f32,           // 0 = the levels add up, above = share of the wider level in each mix
}

const NO_ROW: u32 = 0xFFFFFFFFu;

@group(0) @binding(0) var<uniform> frame: Frame;
@group(0) @binding(1) var<storage, read> lights: array<Light>;
@group(0) @binding(2) var<storage, read> materials: array<Material>;
// D21 palettes: 256 columns (受光位置 0..1) x 256 rows (row index), layer 2 slot = louver open, 2 slot + 1 = closed;
// OKLab (L, a, b, 1). Slot 0 is the world's palette, the others belong to regions (use_palette_at).
@group(0) @binding(3) var palette: texture_2d_array<f32>;
// Row attributes, 256 per layer in the order of the layers.
@group(0) @binding(4) var<storage, read> palette_rows: array<PaletteRow>;
@group(0) @binding(5) var<uniform> shadow: Shadow;
@group(0) @binding(6) var<storage, read> local_view_proj: array<mat4x4f>;
@group(0) @binding(7) var shadow_cascades: texture_depth_2d_array;
@group(0) @binding(8) var shadow_local: texture_depth_2d_array;
@group(0) @binding(9) var shadow_sampler: sampler_comparison;   // Less, linear (2x2 hardware PCF per tap)
@group(0) @binding(10) var light_cookies: texture_2d_array<f32>;
@group(0) @binding(11) var cookie_sampler: sampler;              // linear, repeat
@group(0) @binding(12) var<uniform> fog: Fog;
@group(0) @binding(13) var<uniform> probes: Probe;
// L1 SH of incident luminance (c0, cx, cy, cz), raw physical units: the grid with the louver open, behind it along z that
// of the sky alone at radiance 1 and, when the louver matters, the one with the louver closed (one sampled texture instead
// of three; binding 15 is free).
@group(0) @binding(14) var probe_sh_grid: texture_3d<f32>;
// r = AO, g = validity (below 0.5 inside geometry, else 1 - (2 × density level + interpolated) / 255), b = D22 secondary
// row / 255, a = row weight. Behind it along z (sky_offset) the walls: how far the probe sees along +x, -x, +y, -y,
// +z, -z, five bits each from the lowest of r up, in 1/30 of the spacing (31 = no wall).
@group(0) @binding(16) var probe_aux: texture_3d<f32>;

const PI: f32 = 3.14159265;

@vertex
fn vs_main(@builtin(vertex_index) index: u32) -> @builtin(position) vec4f {
    let uv = vec2f(f32((index << 1u) & 2u), f32(index & 2u));
    return vec4f(uv * 2.0 - 1.0, 0.0, 1.0);
}

fn luminance(c: vec3f) -> f32 {
    return dot(c, vec3f(0.2126, 0.7152, 0.0722));
}

// ---- OKLab (Björn Ottosson). Same formulas as ZEngine.Core.OkLab (FromLinearSrgb / ToLinearSrgb / GamutClip). ----

fn cbrt(x: f32) -> f32 {
    return sign(x) * pow(abs(x), 1.0 / 3.0);
}

fn oklab_from_linear_srgb(c: vec3f) -> vec3f {
    let l = cbrt(0.4122214708 * c.r + 0.5363325363 * c.g + 0.0514459929 * c.b);
    let m = cbrt(0.2119034982 * c.r + 0.6806995451 * c.g + 0.1073969566 * c.b);
    let s = cbrt(0.0883024619 * c.r + 0.2817188376 * c.g + 0.6299787005 * c.b);
    return vec3f(
        0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
        1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
        0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s);
}

fn oklab_to_linear_srgb(lab: vec3f) -> vec3f {
    var l = lab.x + 0.3963377774 * lab.y + 0.2158037573 * lab.z;
    var m = lab.x - 0.1055613458 * lab.y - 0.0638541728 * lab.z;
    var s = lab.x - 0.0894841775 * lab.y - 1.2914855480 * lab.z;
    l = l * l * l;
    m = m * m * m;
    s = s * s * s;
    return vec3f(
        4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s,
        -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s,
        -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s);
}

fn in_gamut(c: vec3f) -> bool {
    return all(c >= vec3f(0.0)) && all(c <= vec3f(1.0));
}

// D21 saturation clip: keep L (clamped 0..1) and hue, bisect the chroma scale 8 times until linear sRGB fits [0, 1].
fn oklab_gamut_clip(lab: vec3f) -> vec3f {
    let lightness = clamp(lab.x, 0.0, 1.0);
    var rgb = oklab_to_linear_srgb(vec3f(lightness, lab.yz));
    if (in_gamut(rgb)) {
        return rgb;
    }
    var low = 0.0;
    var high = 1.0;
    for (var i = 0; i < 8; i = i + 1) {
        let mid = 0.5 * (low + high);
        if (in_gamut(oklab_to_linear_srgb(vec3f(lightness, lab.yz * mid)))) {
            low = mid;
        } else {
            high = mid;
        }
    }
    rgb = oklab_to_linear_srgb(vec3f(lightness, lab.yz * low));
    return clamp(rgb, vec3f(0.0), vec3f(1.0));
}

// ---- palette ----

// Per-frame IGN of the current pixel (frame_ign), set once in fs_main: ramp seam dither, PCF / PCSS rotation; TAA
// averages the per-frame patterns (蓝噪声纹理待 S4).
var<private> pixel_noise: f32;

// One palette layer (2 slot = open, 2 slot + 1 = closed) at 受光位置 x: textureLoad of the two nearest columns, interpolated by hand.
fn palette_texel(row: u32, x: f32, layer: i32) -> vec3f {
    let u = clamp(x, 0.0, 1.0) * 255.0;
    let u0 = min(u32(floor(u)), 255u);
    let u1 = min(u0 + 1u, 255u);
    let a = textureLoad(palette, vec2i(i32(u0), i32(row)), layer, 0).rgb;
    let b = textureLoad(palette, vec2i(i32(u1), i32(row)), layer, 0).rgb;
    return mix(a, b, u - f32(u0));
}

// The palettes of the place being shaded (预研规划 第 3 节 "区域调色板"): that of its region and, near a face to a region with
// another one, that one's share. All lookups below go by it; slot 0 alone until use_palette_at sets it.
struct PaletteMix {
    slot: u32,
    other: u32,
    weight: f32,                  // share of other, at most 0.5
}

var<private> palette_mix: PaletteMix;

// Finds the palettes at world position p. The region is the smallest box around p, outside all of them the nearest (then
// the point of it nearest to p counts, so the outside continues what is inside). Of the faces that region has in common
// with others the nearest one mixes: half and half on the face, smoothstep over half_width on both sides.
// RegionPalettes.At mirrors it.
fn palettes_at(p: vec3f) -> PaletteMix {
    if (frame.palette_region_count == 0u) {
        return PaletteMix(0u, 0u, 0.0);
    }
    var own = 0u;
    var at = p;
    var nearest = 1e30;
    for (var i = 0u; i < frame.palette_region_count && nearest > 0.0; i = i + 1u) {
        let q = clamp(p, frame.palette_regions[i].min, frame.palette_regions[i].max);
        let d2 = dot(p - q, p - q);
        if (d2 < nearest) {
            nearest = d2;
            own = i;
            at = q;
        }
    }
    let slot = frame.palette_regions[own].slot;
    var result = PaletteMix(slot, slot, 0.0);
    var closest = 1e30;
    for (var k = 0u; k < frame.palette_border_count; k = k + 1u) {
        let sides = vec2u(frame.palette_borders[k].regions & 0xFFFFu, frame.palette_borders[k].regions >> 16u);
        if (sides.x != own && sides.y != own) {
            continue;
        }
        let half_width = frame.palette_borders[k].half_width;
        let d = distance(at, clamp(at, frame.palette_borders[k].min, frame.palette_borders[k].max));
        if (d >= half_width || d >= closest) {
            continue;
        }
        closest = d;
        result.other = frame.palette_regions[select(sides.x, sides.y, sides.x == own)].slot;
        result.weight = smoothstep(0.0, 1.0, 0.5 - 0.5 * d / half_width);
    }
    return result;
}

// Makes the palettes at p those of the lookups that follow.
fn use_palette_at(p: vec3f) {
    palette_mix = palettes_at(p);
}

// Palette color (OKLab) of a row in one slot, open and closed layers blended by the louver (D22).
fn slot_palette(slot: u32, row: u32, x: f32) -> vec3f {
    let layer = i32(slot * 2u);
    return mix(palette_texel(row, x, layer), palette_texel(row, x, layer + 1), frame.palette_blend);
}

// Palette color (OKLab) of a row at the place set by use_palette_at.
fn sample_palette(row: u32, x: f32) -> vec3f {
    let own = slot_palette(palette_mix.slot, row, x);
    if (palette_mix.weight <= 0.0) {
        return own;
    }
    return mix(own, slot_palette(palette_mix.other, row, x), palette_mix.weight);
}

// Row attributes of the layer that dominates the blend (steps cannot be interpolated); edge, dither and ink are blended.
fn slot_palette_row(slot: u32, row: u32) -> PaletteRow {
    let first = slot * 512u + row;
    var r = palette_rows[first];
    let closed = palette_rows[first + 256u];
    if (frame.palette_blend > 0.5) {
        r.steps = closed.steps;
    }
    r.edge = mix(r.edge, closed.edge, frame.palette_blend);
    r.dither = mix(r.dither, closed.dither, frame.palette_blend);
    r.ink = mix(r.ink, closed.ink, frame.palette_blend);
    return r;
}

// The same at the place set by use_palette_at: the region's own steps, edge, dither and ink mixed with the neighbour's.
fn palette_row(row: u32) -> PaletteRow {
    var r = slot_palette_row(palette_mix.slot, row);
    if (palette_mix.weight > 0.0) {
        let other = slot_palette_row(palette_mix.other, row);
        r.edge = mix(r.edge, other.edge, palette_mix.weight);
        r.dither = mix(r.dither, other.dither, palette_mix.weight);
        r.ink = mix(r.ink, other.ink, palette_mix.weight);
    }
    return r;
}

// Soft stair over n levels L_k = k / (n - 1) with stepping s (RampMath.SoftStair mirrors it): u = x (n - 1),
// k = floor(u), t = u - k + t_offset, t_lin = clamp((t - 0.5) / max(1 - s, 1e-3) + 0.5, 0, 1),
// g = mix(t_lin, smoothstep(t_lin), s), result (k + g) / (n - 1). s = 0 = identity, s < 1 continuous, s = 1 = round.
fn soft_stair(x: f32, levels: u32, s: f32, t_offset: f32) -> f32 {
    let n = f32(max(levels, 2u)) - 1.0;
    let u = clamp(x, 0.0, 1.0) * n;
    let k = floor(u);
    let t = u - k + t_offset;
    let t_lin = clamp((t - 0.5) / max(1.0 - s, 1e-3) + 0.5, 0.0, 1.0);
    let g = mix(t_lin, t_lin * t_lin * (3.0 - 2.0 * t_lin), s);
    return clamp((k + g) / n, 0.0, 1.0);
}

// D22：每行 ramp 曲线/分阶 + 蓝噪声接缝，查调色板 ramp 表
// Base curve smoothstep(x); rows with ramp.steps > 0 then go through the soft stair with palette.stepping over
// palette.steps levels (0 = the row's ramp.steps). The per-frame IGN moves t by (noise - 0.5) x dither x s x (n - 1)
// (the row's dither in 受光位置 units, scaled by the stepping), so it only jitters the seams and vanishes at s = 0.
// Rows with ramp.steps = 0 stay smooth.
fn ramp(row: u32, x: f32) -> f32 {
    let own = row_ramp(slot_palette_row(palette_mix.slot, row), x);
    if (palette_mix.weight <= 0.0) {
        return own;
    }
    // Mixed after the stair: rows with other steps next door meet without an edge.
    return mix(own, row_ramp(slot_palette_row(palette_mix.other, row), x), palette_mix.weight);
}

fn row_ramp(r: PaletteRow, x: f32) -> f32 {
    let base = smoothstep(0.0, 1.0, x);
    if (r.steps == 0u || frame.palette_stepping <= 0.0) {
        return base;
    }
    var levels = r.steps;
    if (frame.palette_steps >= 2u) {
        levels = frame.palette_steps;
    }
    let s = frame.palette_stepping;
    let offset = (pixel_noise - 0.5) * r.dither * s * f32(max(levels, 2u) - 1u);
    return soft_stair(base, levels, s, offset);
}

// Unit-luminance color of a palette row at palette position x (OKLab lookup, open / closed blended, no ramp): linear
// sRGB divided by its luminance; white without the row or for a near-black color. The atmosphere hue of fog apply.
fn palette_hue(row: u32, x: f32) -> vec3f {
    if (row == NO_ROW) {
        return vec3f(1.0);
    }
    return hue_of(sample_palette(row, x));
}

// Color of an emissive surface of kind sky (D24): of the row each profile names at the lightness of the surface's own
// color, or that color itself, mixed in OKLab by the shares of the profiles, times sky.intensity.
fn atmosphere_sky(own_rgb: vec3f) -> vec3f {
    if (frame.atmosphere_count == 0u) {
        return own_rgb;
    }
    let own = oklab_from_linear_srgb(own_rgb);
    var lab = vec3f(0.0);
    for (var i = 0u; i < frame.atmosphere_count; i = i + 1u) {
        let profile = frame.atmospheres[i];
        var c = own;
        if (profile.sky_row != NO_ROW) {
            c = sample_palette(profile.sky_row, clamp(own.x, 0.0, 1.0));
        }
        lab = lab + c * profile.weight;
    }
    return oklab_gamut_clip(lab) * frame.sky_intensity;
}

// Hue of the indirect light of lit materials (D35): ambient.row, or those of the profiles mixed in OKLab.
fn ambient_light_hue(x: f32) -> vec3f {
    if (frame.atmosphere_count == 0u) {
        return palette_hue(frame.decal_rows.w, x);
    }
    var lab = vec3f(0.0);
    for (var i = 0u; i < frame.atmosphere_count; i = i + 1u) {
        let profile = frame.atmospheres[i];
        var c = vec3f(1.0, 0.0, 0.0);
        if (profile.ambient_row != NO_ROW) {
            c = sample_palette(profile.ambient_row, x);
        }
        lab = lab + c * profile.weight;
    }
    return hue_of(lab);
}

fn hue_of(lab: vec3f) -> vec3f {
    let rgb = oklab_gamut_clip(lab);
    let lum = luminance(rgb);
    if (lum < 1e-3) {
        return vec3f(1.0);
    }
    return rgb / lum;
}

fn range_window(dist: f32, range: f32) -> f32 {
    if (range <= 0.0) {
        return 1.0;
    }
    let r = dist / range;
    let w = clamp(1.0 - r * r * r * r, 0.0, 1.0);
    return w * w;
}

// Interleaved gradient noise (Jimenez 2014) from the pixel position.
fn ign(p: vec2f) -> f32 {
    return fract(52.9829189 * fract(dot(p, vec2f(0.06711056, 0.00583715))));
}

// IGN moved 5.588238 px per TAA frame over a 64-frame cycle (Jimenez 2014), so TAA converges the spatial dither;
// frame_index = 0 without TAA (the static pattern).
fn frame_ign(p: vec2f) -> f32 {
    return ign(p + 5.588238 * f32(frame.frame_index % 64u));
}

// Projects a world point; returns (uv, depth) or depth < 0 when outside the map.
fn project(view_proj: mat4x4f, p: vec3f) -> vec3f {
    let clip = view_proj * vec4f(p, 1.0);
    if (clip.w <= 0.0) {
        return vec3f(0.0, 0.0, -1.0);
    }
    let ndc = clip.xyz / clip.w;
    let uv = vec2f(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
    if (any(uv < vec2f(0.0)) || any(uv > vec2f(1.0)) || ndc.z > 1.0) {
        return vec3f(0.0, 0.0, -1.0);
    }
    return vec3f(uv, max(ndc.z, 0.0));
}

// The cascade of a point: the one of its depth or, for what only a mirrored view sees beside or above the main frustum, the
// first larger one whose map reaches it. In the main view that is always the one of its depth. cascade_count = none.
fn cascade_at(p: vec3f, view_depth: f32) -> u32 {
    var c = cascade_index(view_depth);
    while (c < shadow.cascade_count) {
        if (project(shadow.cascade_view_proj[c], p).z >= 0.0) {
            break;
        }
        c = c + 1u;
    }
    return c;
}

fn cascade_index(view_depth: f32) -> u32 {
    for (var c = 0u; c < shadow.cascade_count; c = c + 1u) {
        if (view_depth < shadow.cascade_far[c]) {
            return c;
        }
    }
    return shadow.cascade_count;
}

// Point light: cube face by major axis of light -> point, in shadow layer order +X,-X,+Y,-Y,+Z,-Z.
fn cube_face(v: vec3f) -> u32 {
    let a = abs(v);
    if (a.x >= a.y && a.x >= a.z) {
        return select(1u, 0u, v.x > 0.0);
    }
    if (a.y >= a.z) {
        return select(3u, 2u, v.y > 0.0);
    }
    return select(5u, 4u, v.z > 0.0);
}

// Antiderivative of the louver box wave (open band [0, open) of every period, cookie texels).
fn louver_antiderivative(y: f32) -> f32 {
    let n = floor(y / fog.cookie_period);
    return n * fog.cookie_open + min(y - n * fog.cookie_period, fog.cookie_open);
}

// Mean louver transmission over the cookie-texel interval between a and b (FogMath.LouverAverage mirrors it): exact for
// the box wave, so stripes narrower than a march step neither alias nor shimmer. Shorter than 1e-3 texel = a point sample.
fn louver_average(a: f32, b: f32) -> f32 {
    let lo = min(a, b);
    let hi = max(a, b);
    let shift = floor(lo / fog.cookie_period) * fog.cookie_period;
    if (hi - lo < 1e-3) {
        return select(0.0, 1.0, lo - shift < fog.cookie_open);
    }
    return (louver_antiderivative(hi - shift) - louver_antiderivative(lo - shift)) / (hi - lo);
}

// Narrowest louver penumbra in cookie texels: the edge ramp of the cookie texture (Cookies.EdgeSoftness).
const COOKIE_MIN_PENUMBRA: f32 = 2.0;

// Light path from the louver (height cookie.source_y) down to p along the main light.
fn louver_distance(light: Light, p: vec3f) -> f32 {
    return max(0.0, (shadow.cookie_source_y - p.y) / max(-light.direction.y, 0.05));
}

// Main light louver with a penumbra: the effective sun angle blurs each stripe edge by the light path from the louver
// to p, w = d_src × penumbra_tan in cookie texels (penumbra_tan = 2 tan(angle_eff / 2): shadow.sun_tan on surfaces,
// fog.vol_sun_tan in the froxels); the value is the box-filtered stripe wave over [y - w/2, y + w/2] (louver_average).
// extra_texels widens the filter (froxel footprint); never narrower than COOKIE_MIN_PENUMBRA.
fn louver_cookie(light: Light, p: vec3f, extra_texels: f32, penumbra_tan: f32) -> f32 {
    let texels = light.cookie_scale * f32(textureDimensions(light_cookies).y);
    let y = (shadow.light_rotation * vec4f(p, 1.0)).y * texels;
    let w = max(max(louver_distance(light, p) * penumbra_tan * texels, COOKIE_MIN_PENUMBRA), extra_texels);
    return louver_average(y - 0.5 * w, y + 0.5 * w);
}

// Cookie transmission: main directional light = louver stripes with a distance-dependent penumbra (louver_cookie),
// spot = its shadow projection uv. Point lights and other directional lights have no cookie.
fn cookie(index: u32, light: Light, p: vec3f) -> f32 {
    if (light.cookie_layer == 0u) {
        return 1.0;
    }
    var uv: vec2f;
    if (light.kind == 0u && index == shadow.main_light) {
        return louver_cookie(light, p, 0.0, shadow.sun_tan);
    } else if (light.kind == 2u && light.shadowed != 0u) {
        let q = project(local_view_proj[light.shadow_layer], p);
        if (q.z < 0.0) {
            return 0.0;
        }
        uv = q.xy;
    } else {
        return 1.0;
    }
    return textureSampleLevel(light_cookies, cookie_sampler, uv, light.cookie_layer, 0.0).r;
}

// ---- probes (D22 indirect light; Probes/ProbeBaker.cs bakes, ProbeVolume.cs mirrors the SH math) ----

const SH_Y0: f32 = 0.282094792;
const SH_Y1: f32 = 0.488602512;

// Weight factor of a probe hidden by a wall or the surface itself (ProbeVolume.Hidden).
const PROBE_HIDDEN: f32 = 1e-9;

// Further factor of a probe that sees the wall itself (ProbeVolume.Walled).
const PROBE_WALLED: f32 = 1e-5;

// Height above the surface from which on a probe counts fully, in spacings (ProbeVolume.Front).
const PROBE_FRONT: f32 = 0.1;

// Shift of the sample point towards the camera, in spacings (ProbeVolume.ViewBias).
const PROBE_VIEW_BIAS: f32 = 0.01;

struct ProbeSample {
    irradiance: f32,      // irradiance for the normal x exposure x probe.intensity (0 without a normal)
    mean_radiance: f32,   // mean incident radiance (L0) x exposure x probe.intensity
    ao: f32,              // interpolated probe AO (1 = open)
    row: u32,             // D22 secondary row of the strongest-weighted probe
    weight: f32,          // its interpolated weight (0 = none)
    lobe: vec3f,          // toward the brightest side, 0 = even light .. about 1.7 = from one direction (0 without a normal)
    valid: bool,          // false = no grid or no valid probe around p (callers fall back to light.ambient)
}

// Irradiance of L1 coefficients (c0, cx, cy, cz) for normal n: π c0 Y0 + 2π/3 Y1 (c · n) with the linear part limited
// to |2π/3 Y1 c| ≤ π c0 Y0 (deringing: no negative lobe opposite a sky opening). Mirrors ProbeVolume.Irradiance.
fn probe_irradiance(sh: vec4f, n: vec3f) -> f32 {
    let mean = sh.x * SH_Y0;
    if (mean <= 0.0) {
        return 0.0;
    }
    var linear = sh.yzw * SH_Y1;
    let limit = 1.5 * mean;
    let len = length(linear);
    if (len > limit) {
        linear = linear * (limit / len);
    }
    return max(PI * mean + (2.0 * PI / 3.0) * dot(linear, n), 0.0);
}

// L1 coefficients of the lights at one probe. Closed is without the sun, so the louver and an atmosphere profile that dims
// the sun (sun.intensity) both take its bounce out by blending to it; a sun above 1 goes on past open. A share of
// exactly 0 or 1 returns one state alone and fetched values are clamped to the half-float range, so a bad texel in the
// unused state never leaks in through 0 x inf.
fn probe_light_sh(texel: vec3i) -> vec4f {
    let limit = vec4f(65000.0);
    if (probes.closed_offset == 0 || probes.closed_share == 0.0) {
        return clamp(textureLoad(probe_sh_grid, texel, 0), -limit, limit);
    }
    let closed = clamp(textureLoad(probe_sh_grid, texel + vec3i(0, 0, probes.closed_offset), 0), -limit, limit);
    if (probes.closed_share >= 1.0) {
        return closed;
    }
    return mix(clamp(textureLoad(probe_sh_grid, texel, 0), -limit, limit), closed, probes.closed_share);
}

fn probe_sh(texel: vec3i) -> vec4f {
    return probe_light_sh(texel) + textureLoad(probe_sh_grid, texel + vec3i(0, 0, probes.sky_offset), 0) * probes.sky_radiance;
}

// How much the grid counts at grid coordinates g: 1, and near the edge of a streamed world's window less, down to 0.
fn probe_fade(g: vec3f) -> f32 {
    if (probes.fade <= 0.0) {
        return 1.0;
    }
    let inside = min(g - vec3f(probes.low), vec3f(probes.high) - g);
    return clamp(min(inside.x, min(inside.y, inside.z)) * probes.fade, 0.0, 1.0);
}

// The corners (bit = dx + 2 dy + 4 dz) of the cell at base that a wall hides from grid coordinates g: in bits 8 to 15
// those that see it, in bits 0 to 7 also those that see two such corners along the edges of the cell. Mirrors ProbeVolume.HiddenCorners.
fn probe_hidden_corners(base: vec3i, g: vec3f) -> u32 {
    var hidden = 0u;
    var free = vec3u(0u);
    for (var c = 0u; c < 8u; c = c + 1u) {
        let offset = vec3u(c & 1u, (c >> 1u) & 1u, (c >> 2u) & 1u);
        let coord = min(base + vec3i(offset), probes.high);
        let walls = pack4x8unorm(textureLoad(probe_aux, (coord & probes.wrap) + vec3i(0, 0, probes.sky_offset), 0));
        let sight = (vec3u(walls) >> (vec3u(0u, 10u, 20u) + offset * 5u)) & vec3u(31u);
        let is_free = sight == vec3u(31u);
        free = free | (select(vec3u(0u), vec3u(1u), is_free) << vec3u(c));
        if (any(!is_free & (abs(g - vec3f(coord)) * 30.0 > vec3f(sight) + 0.001))) {
            hidden = hidden | (1u << c);
        }
    }
    let walled = hidden << 8u;
    for (var i = 0; i < 2; i = i + 1) {
        let near_x = (((hidden & 0x55u) << 1u) | ((hidden >> 1u) & 0x55u)) & free.x;
        let near_y = (((hidden & 0x33u) << 2u) | ((hidden >> 2u) & 0x33u)) & free.y;
        let near_z = (((hidden & 0x0Fu) << 4u) | ((hidden >> 4u) & 0x0Fu)) & free.z;
        hidden = hidden | (near_x & near_y) | (near_y & near_z) | (near_x & near_z);
    }
    return hidden | walled;
}

// Where the light at a surface point is looked up: normal_bias along n, and a little towards the camera, which is on the
// open side of every wall.
fn probe_sample_point(p: vec3f, n: vec3f) -> vec3f {
    let to_camera = frame.camera_pos - p;
    return p + n * probes.normal_bias + to_camera * (PROBE_VIEW_BIAS * probes.spacing / max(length(to_camera), probes.spacing));
}

// Interpolates the 8 probes around p. With a normal (has_normal): the sample point is probe_sample_point and each
// probe is weighted by (max(0, dot(dir to probe, n)) × 0.5 + 0.5)²; probes behind the surface or a wall hardly count
// (PROBE_HIDDEN). Fog and particles have no normal and take every valid probe. Always trilinear × validity. No weight at
// all = invalid (fallback to light.ambient).
fn sample_probes(p: vec3f, n: vec3f, has_normal: bool) -> ProbeSample {
    var result: ProbeSample;
    result.irradiance = 0.0;
    result.mean_radiance = 0.0;
    result.ao = 1.0;
    result.row = 0u;
    result.weight = 0.0;
    result.lobe = vec3f(0.0);
    result.valid = false;
    if (probes.enabled == 0u) {
        return result;
    }
    var ps = p;
    if (has_normal) {
        ps = probe_sample_point(p, n);
    }
    let at = (ps - probes.origin) / probes.spacing;
    let fade = probe_fade(at);
    if (fade <= 0.0) {
        return result;
    }
    let g = clamp(at, vec3f(probes.low), vec3f(probes.high));
    let base = min(vec3i(floor(g)), max(probes.high - vec3i(1), probes.low));
    let f = clamp(g - vec3f(base), vec3f(0.0), vec3f(1.0));
    var sh = vec4f(0.0);
    var total = 0.0;
    var ao = 0.0;
    var rows: array<u32, 8>;
    var row_weights: array<f32, 8>;
    var best = 0u;
    var hidden = 0u;
    if (has_normal) {
        hidden = probe_hidden_corners(base, g);
    }
    for (var c = 0u; c < 8u; c = c + 1u) {
        let offset = vec3u(c & 1u, (c >> 1u) & 1u, (c >> 2u) & 1u);
        let coord = min(base + vec3i(offset), probes.high);
        let texel = coord & probes.wrap;
        let aux = textureLoad(probe_aux, texel, 0);
        let tri = mix(vec3f(1.0) - f, f, vec3f(offset));
        var w = tri.x * tri.y * tri.z * step(0.5, aux.g);
        if (has_normal) {
            let to_probe = probes.origin + vec3f(coord) * probes.spacing - p;
            let facing = max(0.0, dot(to_probe / max(length(to_probe), 1e-4), n)) * 0.5 + 0.5;
            w = w * facing * facing * max(smoothstep(0.0, PROBE_FRONT * probes.spacing, dot(to_probe, n)), PROBE_HIDDEN);
            if (((hidden >> c) & 1u) != 0u) {
                w = w * PROBE_HIDDEN;
            }
            if (((hidden >> (c + 8u)) & 1u) != 0u) {
                w = w * PROBE_WALLED;
            }
        }
        // Corners without weight (invalid probe, trilinear 0) are skipped rather than multiplied by 0.
        if (w <= 0.0) {
            continue;
        }
        sh = sh + probe_sh(texel) * w;
        ao = ao + aux.r * w;
        total = total + w;
        rows[c] = u32(round(aux.b * 255.0));
        row_weights[c] = aux.a * w;
        if (row_weights[c] > row_weights[best]) {
            best = c;
        }
    }
    if (total < 1e-30) {
        return result;
    }
    let inv_total = 1.0 / total;
    sh = sh * inv_total;
    let scale = frame.exposure * probes.intensity * fade;
    result.valid = true;
    result.ao = mix(1.0, ao * inv_total, fade);
    result.mean_radiance = max(sh.x * SH_Y0, 0.0) * scale;
    if (has_normal) {
        result.irradiance = probe_irradiance(sh, n) * scale;
        result.lobe = sh.yzw * (SH_Y1 / max(sh.x * SH_Y0, 1e-6));
    }
    if (row_weights[best] > 0.0) {
        result.row = rows[best];
        var weight = 0.0;
        for (var c = 0u; c < 8u; c = c + 1u) {
            if (rows[c] == result.row) {
                weight = weight + row_weights[c];
            }
        }
        result.weight = clamp(weight * inv_total, 0.0, 1.0) * fade;
    }
    return result;
}

// Validity of the probe nearest to probe_sample_point (debug.view = probe_validity); 1 without
// a grid.
fn probe_validity(p: vec3f, n: vec3f) -> f32 {
    if (probes.enabled == 0u) {
        return 1.0;
    }
    let at = (probe_sample_point(p, n) - probes.origin) / probes.spacing;
    let g = clamp(round(at), vec3f(probes.low), vec3f(probes.high));
    return step(0.5, textureLoad(probe_aux, vec3i(g) & probes.wrap, 0).g) * step(1e-6, probe_fade(at));
}

// debug.view = probe_blocked: the valid probes around the sample point that a wall hides, dark blue = none to yellow = many;
// red = no visible one is left on this side of the surface. Grey without a grid.
fn probe_blocked_view(p: vec3f, n: vec3f) -> vec3f {
    let at = (probe_sample_point(p, n) - probes.origin) / probes.spacing;
    if (probes.enabled == 0u || probe_fade(at) <= 0.0) {
        return vec3f(0.2);
    }
    let g = clamp(at, vec3f(probes.low), vec3f(probes.high));
    let base = min(vec3i(floor(g)), max(probes.high - vec3i(1), probes.low));
    let hidden = probe_hidden_corners(base, g);
    var blocked = 0.0;
    var is_seen = false;
    for (var c = 0u; c < 8u; c = c + 1u) {
        let coord = min(base + vec3i(vec3u(c & 1u, (c >> 1u) & 1u, (c >> 2u) & 1u)), probes.high);
        if (textureLoad(probe_aux, coord & probes.wrap, 0).g < 0.5) {
            continue;
        }
        if (((hidden >> c) & 1u) != 0u) {
            blocked = blocked + 1.0;
            continue;
        }
        is_seen = is_seen || dot(probes.origin + vec3f(coord) * probes.spacing - p, n) > 0.0;
    }
    if (!is_seen) {
        return vec3f(1.0, 0.1, 0.1);
    }
    return mix(vec3f(0.05, 0.1, 0.3), vec3f(1.0, 0.85, 0.2), blocked / 7.0);
}

// debug.view = probe_levels: the baked probes as balls in front of the surface at view distance max_t (up to 128 cells
// along the view ray), blue = finest density, yellow = every second, red = every fourth, bigger where they are sparser.
// The surfaces stay as dim grey.
fn probe_levels_view(dir: vec3f, max_t: f32, surface: f32) -> vec3f {
    if (probes.enabled == 0u) {
        return vec3f(surface);
    }
    var colors = array<vec3f, 3>(vec3f(0.25, 0.55, 1.0), vec3f(1.0, 0.8, 0.2), vec3f(1.0, 0.25, 0.2));
    let stride = probes.spacing * 0.5;
    for (var i = 1; i <= 256; i = i + 1) {
        let t = f32(i) * stride;
        if (t > max_t + stride) {
            break;
        }
        let g = round((frame.camera_pos + dir * t - probes.origin) / probes.spacing);
        if (any(g < vec3f(probes.low)) || any(g > vec3f(probes.high))) {
            continue;
        }
        let validity = u32(round(textureLoad(probe_aux, vec3i(g) & probes.wrap, 0).g * 255.0));
        let density = 255u - validity;
        if (validity < 128u || (density & 1u) == 1u) {
            continue;
        }
        let level = min(density / 2u, 2u);
        let radius = probes.spacing * (0.05 + 0.05 * f32(level));
        let to_center = probes.origin + g * probes.spacing - frame.camera_pos;
        let along = dot(to_center, dir);
        let off = to_center - dir * along;
        let inside = radius * radius - dot(off, off);
        if (inside <= 0.0 || along <= 0.0 || along - sqrt(inside) > max_t) {
            continue;
        }
        return colors[level] * (0.35 + 0.65 * sqrt(inside) / radius);
    }
    return vec3f(surface);
}

// Debug output; pre-inverted for the present pass tone map, so it always shows the value itself.
fn debug_out(v: vec3f) -> vec4f {
    if (frame.tonemap == 0u) {
        return vec4f(clamp(v, vec3f(0.0), vec3f(1.0)), 1.0);
    }
    let x = clamp(v, vec3f(0.0), vec3f(0.995));
    if (frame.tonemap == 1u) {
        return vec4f(x / (vec3f(1.0) - x), 1.0);
    }
    // Inverse of the shoulder: s - (1 - s) ln(1 - (x - s) / (1 - s)) above s.
    let s = frame.shoulder;
    let k = max(1.0 - s, 1e-4);
    let above = vec3f(s) - k * log(max(vec3f(1.0) - (x - vec3f(s)) / k, vec3f(1e-4)));
    return vec4f(select(x, above, x > vec3f(s)), 1.0);
}

// World position of a full-resolution pixel (pixel coordinates, not centers) at hardware depth z (jittered matrix: the
// depth buffer was rasterized with it).
fn world_position(pixel: vec2f, z: f32) -> vec3f {
    let ndc = vec2f(pixel.x / frame.viewport.x * 2.0 - 1.0, 1.0 - pixel.y / frame.viewport.y * 2.0);
    let world_h = frame.inv_view_proj * vec4f(ndc, z, 1.0);
    return world_h.xyz / world_h.w;
}

// Henyey-Greenstein phase function, cos_theta between the light's travel direction and the direction to the camera.
fn hg_phase(cos_theta: f32, g: f32) -> f32 {
    let g2 = g * g;
    let denominator = max(1.0 + g2 - 2.0 * g * cos_theta, 1e-6);
    return (1.0 - g2) / (4.0 * PI * denominator * sqrt(denominator));
}

// ---- froxels (FroxelMath.cs mirrors these) ----

// Distance to the camera at continuous slice coordinate s (0 = froxel.near, slices = froxel.far).
fn slice_distance(s: f32) -> f32 {
    return fog.near * exp(s / f32(fog.slices) * fog.log_ratio);
}

// Continuous slice coordinate of a distance (inverse of slice_distance, unclamped).
fn distance_slice(d: f32) -> f32 {
    return log(max(d, 1e-6) / fog.near) / fog.log_ratio * f32(fog.slices);
}

// World position at froxel grid coordinate g (x, y in froxels from the top-left, z = continuous slice). The volume lives
// in the unjittered view (TAA jitter does not move it).
fn froxel_world(g: vec3f) -> vec3f {
    let pixel = g.xy * fog.tile_px;
    let ndc = vec2f(pixel.x / frame.viewport.x * 2.0 - 1.0, 1.0 - pixel.y / frame.viewport.y * 2.0);
    let h = frame.inv_view_proj_nojitter * vec4f(ndc, 0.99, 1.0);
    let dir = normalize(h.xyz / h.w - frame.camera_pos);
    return frame.camera_pos + dir * slice_distance(g.z);
}
