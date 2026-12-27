// Shared declarations, prepended to every shader (geometry, shadow, lighting, froxel, fog apply, taa, bloom, present).
// Mirrors Gpu/GpuTypes.cs.

// Regions with palettes of their own (RegionPalettes.cs), nearest to the camera first come into the list; it is ordered by
// volume, so the first box that holds a point is the region the point belongs to.
const MAX_PALETTE_REGIONS: u32 = 32u;
const MAX_PALETTE_BORDERS: u32 = 48u;

struct PaletteRegion {
    min: vec3f,
    slot: u32,                  // palette layers 2 slot (open) and 2 slot + 1 (closed)
    max: vec3f,
    _pad: u32,
}

// A face between two regions with different palettes: an axis-aligned rectangle.
struct PaletteBorder {
    min: vec3f,
    regions: u32,               // indices into palette_regions: low 16 bits one side, high 16 bits the other
    max: vec3f,
    half_width: f32,            // the palettes mix up to this far from the face (m), above 0
}

// The rows of an atmosphere profile (AtmosphereSet.cs, D24) and its share of the current weather.
const MAX_ATMOSPHERES: u32 = 4u;

struct AtmosphereRows {
    sky_row: u32,               // NO_ROW = the color of the material
    ambient_row: u32,           // NO_ROW = white
    weight: f32,
    _pad: u32,
}

struct Frame {
    view_proj: mat4x4f,
    inv_view_proj: mat4x4f,
    camera_pos: vec3f,
    light_count: u32,
    ambient: vec3f,
    exposure: f32,
    clear_color: vec3f,
    palette_blend: f32,         // D22: palette layer blend, 0 = open, 1 = closed (1 - louver.openness)
    viewport: vec2f,
    light_scale: f32,           // palette.light_scale: 受光位置 x = 1 - exp(-L x light_scale)
    texture_luma_weight: f32,   // palette.texture_luma_weight
    edge_strength: f32,         // palette.edge_strength
    tonemap: u32,               // present.tonemap: 0 clamp, 1 Reinhard, 2 shoulder
    shoulder: f32,              // present.shoulder
    bloom_intensity: f32,       // bloom.intensity (0 = bloom off or debug view)
    view_proj_nojitter: mat4x4f,      // view_proj without the TAA jitter (motion vectors)
    inv_view_proj_nojitter: mat4x4f,  // its inverse (froxel rays, background motion)
    prev_view_proj: mat4x4f,          // unjittered view_proj of the previous frame (= current without TAA history)
    jitter: vec2f,                    // TAA jitter in pixels: jittered pixel = unjittered pixel + jitter (0 = TAA off)
    frame_index: u32,                 // TAA frame counter for the per-frame IGN offset (0 = TAA off)
    palette_stepping: f32,            // palette.stepping: soft stair strength of surface rows with ramp.steps > 0
    palette_steps: u32,               // palette.steps: level count, 0 = each row's ramp.steps
    time: f32,                        // seconds (frame counter / 60): foliage wind
    prev_time: f32,                   // time of the previous frame (foliage motion vectors)
    post_debug: u32,                  // 1 = present shows the vignette factor (debug.view = vignette)
    wind: vec4f,                      // wind.*: xy horizontal direction (world x, z), z strength (m), w speed (rad/s)
    decal_rows: vec4u,                // palette rows of gbuffer.decal r, g, b (decal.row_*; NO_ROW = off), w ambient.row (D35: row coloring the indirect light of lit materials, NO_ROW = white; atmospheres have their own)
    decal_params: vec4f,              // x decal.dark_strength, y foliage.translucency, z wet.darken, w wet.sheen (D23)
    post: vec4f,                      // x vignette strength (after post zones), y post.vignette_inner, z post.vignette_outer, w post.dither
    palette_region_count: u32,        // 0 = one palette (slot 0) everywhere
    palette_border_count: u32,
    extra_pixel: f32,                 // planar reflection: size of a pixel in pixels of the main picture, less 1 (0 = main view)
    _pad_palette1: u32,
    palette_regions: array<PaletteRegion, MAX_PALETTE_REGIONS>,
    palette_borders: array<PaletteBorder, MAX_PALETTE_BORDERS>,
    sky_intensity: f32,               // sky.*: emissive surfaces of kind sky in the current weather
    sky_fog: f32,
    sky_fog_bias: f32,
    atmosphere_count: u32,            // 0 = the scene has no atmosphere profiles
    atmospheres: array<AtmosphereRows, MAX_ATMOSPHERES>,
}

// D21 material record, indexed by the material index stored in gbuffer.material.a (bits 0..14).
struct Material {
    palette_row: u32,
    coeff_a: f32,             // D21 a: pull of the base color toward avg_color
    t: f32,                   // D21 t: texture color detail kept; per pixel t = gbuffer.albedo.a x t
    normal_scale: f32,        // glTF normalTexture.scale
    avg_color: vec3f,         // linear average texture color x baseColorFactor (avg_color of the .materials file)
    emissive: u32,
    occlusion_strength: f32,  // glTF occlusionTexture.strength
    secondary_row: u32,       // D21 secondary palette row (moss, rust, dust)
    secondary_weight: f32,
    ao_small: f32,            // D22 小尺度 AO 强度 (.materials ao_small, default 1): scales ao.strength
    emissive_color: vec3f,    // linear color of emissive surfaces (.materials emissive_color)
    has_emissive_color: u32,  // 0 = emissive surfaces keep base color x texture (no .materials file)
    flags: u32,               // bit 0 FOLIAGE_FLAG: alpha-tested card (dressing), wind, foliage.translucency; bit 1 LIT_FLAG; bit 2 SKY_FLAG
    alpha_cutoff: f32,        // foliage: atlas alpha cutoff
    wrap: f32,                // N·L -> (N·L + wrap) / (1 + wrap)
    wind: f32,                // foliage: multiplier of wind.strength
    weather: vec4f,           // layer 2 material mask amounts: x moss, y streak, z dust, w crevice grime
    wetness: f32,             // D23 wet surface 0..1 (.materials wetness): darker 受光位置 + main light sheen (wetness.wgsl)
    rain_dry: f32,            // rain wetness speed exponent (.materials rain_dry, default 1): wet = surface^rain_dry (rain.wgsl)
    specular: f32,            // D33 highlight strength (.materials specular, default 0 = none; lit only, specular.wgsl)
    roughness: f32,           // D33 size of the highlight, 0.1..1 (.materials roughness)
    brush_light: f32,         // painted band highlight of rough metal (.materials brush_light, default 0 = none; lit only, brush_light.wgsl)
    transmission: f32,        // light through a thin sheet (transmission.wgsl), 0 = none
    transmission_row: u32,    // palette row that colors it, 0xFFFFFFFF = as the lit side
    transmission_depth: f32,  // thickest body it gets through (m)
}

const FOLIAGE_FLAG: u32 = 1u;
// D35: material.<name>.shading = lit (albedo x colored light instead of the palette lookup).
const LIT_FLAG: u32 = 2u;
// D24 / D35: emissive material of kind sky (material.<name>.emissive_kind = sky): color and fog come from the atmosphere
// profiles (atmosphere_sky, sky.fog); without profiles the only pixels FogApply leaves unfogged.
const SKY_FLAG: u32 = 4u;
// material.<name>.hatch = 1: groups of pen strokes, more of them in the dark (hatch.wgsl).
const HATCH_FLAG: u32 = 8u;
// material.<name>.hatch_along = u: the strokes follow the u axis of the texture instead of v.
const HATCH_ALONG_U_FLAG: u32 = 16u;
// Contour lines with the values of plants (outline.foliage.*: foliage, material.<name>.outline = foliage) or props
// (outline.decor.*: material.<name>.outline = decor); neither = outline.building.*. Bits 5 and 6 are left to D34.
const OUTLINE_FOLIAGE_FLAG: u32 = 128u;
const OUTLINE_DECOR_FLAG: u32 = 256u;

// Mesh instance slot (GpuMeshInstance, 64 bytes): rows 0..2 of the affine world transform (column-vector form:
// world = (dot(row0, p), dot(row1, p), dot(row2, p)) for p = (x, y, z, 1)), base color, material index.
struct Instance {
    row0: vec4f,
    row1: vec4f,
    row2: vec4f,
    base_color: vec3f,
    material: u32,
}

fn instance_point(inst: Instance, p: vec3f) -> vec3f {
    let h = vec4f(p, 1.0);
    return vec3f(dot(inst.row0, h), dot(inst.row1, h), dot(inst.row2, h));
}

fn instance_vector(inst: Instance, v: vec3f) -> vec3f {
    return vec3f(dot(inst.row0.xyz, v), dot(inst.row1.xyz, v), dot(inst.row2.xyz, v));
}

// Normal direction under the transform: cofactor matrix x sign(det) (= inverse transpose up to a positive scale), not normalized.
fn instance_normal(inst: Instance, n: vec3f) -> vec3f {
    let c0 = vec3f(inst.row0.x, inst.row1.x, inst.row2.x);
    let c1 = vec3f(inst.row0.y, inst.row1.y, inst.row2.y);
    let c2 = vec3f(inst.row0.z, inst.row1.z, inst.row2.z);
    let m = cross(c1, c2) * n.x + cross(c2, c0) * n.y + cross(c0, c1) * n.z;
    return m * sign(dot(c0, cross(c1, c2)));
}

// Whether the transform mirrors the mesh (GpuMeshInstance.Mirrored): its triangles then wind the other way round.
fn instance_mirrored(inst: Instance) -> bool {
    return dot(inst.row0.xyz, cross(inst.row1.xyz, inst.row2.xyz)) < 0.0;
}

const MATERIAL_INDEX_MASK: u32 = 0x7FFFu;
const EMISSIVE_BIT: u32 = 0x8000u;

// 3x3 tent filter (1 2 1 / 2 4 2 / 1 2 1) / 16 of t around uv, one texel of t apart (bloom upsampling).
fn tent9(t: texture_2d<f32>, s: sampler, uv: vec2f) -> vec3f {
    let texel = 1.0 / vec2f(textureDimensions(t));
    var sum = textureSampleLevel(t, s, uv, 0.0).rgb * 4.0;
    sum = sum + (textureSampleLevel(t, s, uv + vec2f(-texel.x, 0.0), 0.0).rgb + textureSampleLevel(t, s, uv + vec2f(texel.x, 0.0), 0.0).rgb) * 2.0;
    sum = sum + (textureSampleLevel(t, s, uv + vec2f(0.0, -texel.y), 0.0).rgb + textureSampleLevel(t, s, uv + vec2f(0.0, texel.y), 0.0).rgb) * 2.0;
    sum = sum + textureSampleLevel(t, s, uv - texel, 0.0).rgb + textureSampleLevel(t, s, uv + texel, 0.0).rgb;
    sum = sum + textureSampleLevel(t, s, uv + vec2f(texel.x, -texel.y), 0.0).rgb + textureSampleLevel(t, s, uv + vec2f(-texel.x, texel.y), 0.0).rgb;
    return sum / 16.0;
}

// Axis across the brush strokes of a material with brush_light, in the high bytes of gbuffer.material rg (octahedral, 8 bits
// each). Free there: the pen strokes (hatch.wgsl) that use them are drawn on palette materials only. Cards and grass, which have
// neither, keep the side the camera sees there (foliage_side) when their material has transmission.
fn brush_axis_pack(axis: vec3f) -> vec2u {
    let v = axis / (abs(axis.x) + abs(axis.y) + abs(axis.z));
    let folded = (vec2f(1.0) - abs(v.yx)) * select(vec2f(-1.0), vec2f(1.0), v.xy >= vec2f(0.0));
    return vec2u(round(saturate(select(v.xy, folded, v.z < 0.0) * 0.5 + 0.5) * 255.0)) << vec2u(8u);
}

fn brush_axis_unpack(packed: vec2u) -> vec3f {
    let e = vec2f(packed >> vec2u(8u)) / 255.0 * 2.0 - 1.0;
    let z = 1.0 - abs(e.x) - abs(e.y);
    let folded = (vec2f(1.0) - abs(e.yx)) * select(vec2f(-1.0), vec2f(1.0), e >= vec2f(0.0));
    return normalize(vec3f(select(e, folded, z < 0.0), z));
}
