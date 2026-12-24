// Grass sheet (src/ZEngine.Render/Sheet, ported from the Unity project's GrassSheet; docs/草浪.md): the uniform, the
// noises and the shapes every sheet shader shares: terrain, clouds, color patches, sparse areas, wind. All sheet shaders
// work in the source's left-handed space (x, y, -z of the engine), so hashes and noise give the same pattern as there;
// sheet.view_proj takes that space to clip space. Mirrors GrassSheetUniforms (GrassSheetUniforms.cs).

struct GrassSheet {
    view_proj: mat4x4f,
    camera: vec3f,
    ground_y: f32,
    to_light: vec3f,
    time: f32,
    bounds: vec4f,              // xy center, zw half size of the grass area (xz)
    field: vec4f,               // xy min corner of the covered area, z 1 / its edge, w texel edge (m)
    sunlit: vec4f,              // rgb linear, w strength of the sky mirrored by wet blades
    gold: vec4f,                // rgb linear, w share of the gold that is left (0 in rain)
    sky_horizon: vec4f,         // rgb linear, w how fast it turns into the zenith color
    sky_zenith: vec4f,          // rgb linear, w cos of the sun disc's angular radius (above 1 = none)
    sky_ground: vec4f,          // rgb below the horizon
    daylight: vec4f,            // x sun, y light of the sky, as factors of the look in the .params (atmosphere profiles; 1 without)
    relief: vec4f,              // xy center of the relief mesh, z half edge (0 = none), w half edge of the plain
    floor_center: vec2f,
    cull_margin: vec2f,         // clip space widening of the frustum sides that equals 1 m in the world
    cloud_offset: vec2f,
    min_cell: vec2i,
    resolution: u32,
    gust_count: u32,
    near_capacity: u32,
    far_capacity: u32,
    pixel_scale: f32,           // width of a pixel one meter away (m)
    debug_view: u32,
    floor_rings: u32,
    relief_rings: u32,
    p: GrassSheetParams,
    gust_shapes: array<vec4f, 24>,   // xy arc center, z half width, w strength
    gust_motions: array<vec4f, 24>,  // xy direction, z thickness (m), w random phase
}

struct GrassSheetParams {
    canopy_height: f32,
    edge_fade: f32,
    shadow_depth: f32,
    base_tone: f32,
    noise_scale: f32,
    noise_strength: f32,
    shadow_tone: f32,
    blade_fullness: f32,
    blade_tone_variation: f32,
    tuft_size: f32,
    tuft_size_variation: f32,
    tuft_coverage: f32,
    tuft_cull: f32,
    tuft_tone_variation: f32,
    tuft_raised_tone: f32,
    detail_patch_size: f32,
    detail_size_variation: f32,
    detail_patch_cull: f32,
    detail_tall_chance: f32,
    detail_tall_height: f32,
    highlight_threshold: f32,
    highlight_softness: f32,
    highlight_normal_strength: f32,
    gold_tuft_chance: f32,
    gold_per_tuft: f32,
    gold_height: f32,
    gold_tip_focus: f32,
    gold_sparkle: f32,
    gold_sparkle_rate: f32,
    gold_reflect: f32,
    gold_fade_distance: f32,
    tip_tone: f32,
    transmission: f32,
    transmission_density: f32,
    lit_core: f32,
    terrain_height: f32,
    terrain_size: f32,
    terrain_ridge: f32,
    terrain_offset_x: f32,
    terrain_offset_z: f32,
    terrain_contrast: f32,
    back_shade: f32,
    relief_shadow: f32,
    relief_shadow_length: f32,
    patch_strength: f32,
    patch_size: f32,
    patch_size_variation: f32,
    patch_roughness: f32,
    patch_levels: f32,
    cloud_strength: f32,
    cloud_coverage: f32,
    cloud_size: f32,
    cloud_softness: f32,
    cloud_roughness: f32,
    cloud_edge_width: f32,
    wind_x: f32,
    wind_z: f32,
    wind_speed: f32,
    breeze_scale: f32,
    breeze_height: f32,
    gustiness: f32,
    gust_mean: f32,
    gust_period: f32,
    gust_release: f32,
    gust_front: f32,
    rebound_frequency: f32,
    rebound_damping: f32,
    gust_bow: f32,
    gust_press_depth: f32,
    gust_falloff: f32,
    gust_edge_width: f32,
    gust_wobble: f32,
    sparse_coverage: f32,
    sparse_size: f32,
    blade_radius: f32,
    blade_full_radius: f32,
    blade_spacing: f32,
    blade_length: f32,
    blade_length_variation: f32,
    blade_half_width: f32,
    blade_rest_bend: f32,
    blade_wind_bend: f32,
    blade_tuft_cohesion: f32,
    blade_flutter: f32,
    floor_height: f32,
    occlusion: f32,
    root_darken: f32,
    backlight: f32,
    gloss: f32,
    gloss_power: f32,
    sun_reach: f32,
    sun_reach_range: f32,
    dot_start: f32,
    dot_full: f32,
    dot_amount: f32,
}

const SHEET_TWO_PI = 6.28318530718;
const SHAPE_RANGE = 3.0;           // largest encoded length / width factor
const GOLD_GROUP_SPACING = 0.9;    // m between groups of gold blades
const TALL_GROUP_SPACING = 0.7;    // m between groups of tall thin blades
const GROUP_RADIUS = 0.28;         // group radius / spacing
const TERRAIN_FADE = 8.0;          // m over which the terrain drops to zero at the edge of the area
const TERRAIN_SHADOW_STEPS = 12;
const CLOUD_DEVIATION = 0.067;     // standard deviation of the cloud noise
const CLOUD_SLOPE = 0.30;          // its mean slope at the edge
const WIDTH_VARIATION = 0.3;
const TALL_WIDTH = 0.3;
const SPARSE_DEPTH = 0.625;
const SPARSE_REST_OPEN = 0.119;
const RIDGE_TONE = 2.04;
const RELIEF_SOFTNESS = 0.15;
const GUST_TUFT_SNAP = 0.5;
const SQUEEZE_WIDTH = 0.9;
const SQUEEZE_RISE = 0.16;
const SQUEEZE_TONE = 0.45;
const GROUND_TONE = -0.12;
const LIT_HIGHLIGHT = 0.8;
const GLOW_FACING = 0.5;
const GOLD_THRESHOLD = 0.368;
const GOLD_SHARPNESS = 12.0;       // higher = shorter flashes
const GOLD_CALM = 0.35;            // brightness of a flash without wind
const GOLD_GUST = 0.5;             // lean at which flashes are brightest
const GOLD_MIRROR = 20.0;          // higher = has to face the reflection more exactly
const GOLD_MIRROR_GAIN = 3.0;      // flash of a blade that faces it, making up for the others
const GUST_LAGS = 4;
const SPRING_TAPS = 16;
const BREEZE_LEAN = 0.35;

fn sheet_saturate(x: f32) -> f32 {
    return clamp(x, 0.0, 1.0);
}

fn pcg(v: u32) -> u32 {
    let state = v * 747796405u + 2891336453u;
    let word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

// The sine turns the last bit of p into another gradient, so p is written out in the order the source's compiler chose:
// with it terrain, clouds and gusts lie where they do in the Unity scene.
fn hash22(q: vec2f) -> vec2f {
    let p = vec2f(fma(q.y, 311.7, q.x * 127.1), fma(q.y, 183.3, q.x * 269.5));
    return fract(sin(p) * 43758.5453) * 2.0 - 1.0;
}

fn gradient_noise(p: vec2f) -> f32 {
    let i = floor(p);
    let f = fract(p);
    let u = f * f * (3.0 - 2.0 * f);
    let a = dot(hash22(i), f);
    let b = dot(hash22(i + vec2f(1.0, 0.0)), f - vec2f(1.0, 0.0));
    let c = dot(hash22(i + vec2f(0.0, 1.0)), f - vec2f(0.0, 1.0));
    let d = dot(hash22(i + 1.0), f - 1.0);
    return mix(mix(a, b, u.x), mix(c, d, u.x), u.y) * 0.5 + 0.5;
}

fn quintic(f: vec2f) -> vec2f {
    return f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
}

fn tone_gradient(cell: vec2i) -> vec2f {
    let h = pcg(bitcast<u32>(cell.x) ^ pcg(bitcast<u32>(cell.y) ^ pcg(0x9E37u)));
    let a = f32(h) * (SHEET_TWO_PI / 4294967296.0);
    return vec2f(cos(a), sin(a));
}

fn tone_noise(p: vec2f) -> f32 {
    let cell = floor(p);
    let i = vec2i(cell);
    let f = p - cell;
    let u = quintic(f);
    let n00 = dot(tone_gradient(i), f);
    let n10 = dot(tone_gradient(i + vec2i(1, 0)), f - vec2f(1.0, 0.0));
    let n01 = dot(tone_gradient(i + vec2i(0, 1)), f - vec2f(0.0, 1.0));
    let n11 = dot(tone_gradient(i + vec2i(1, 1)), f - vec2f(1.0, 1.0));
    return mix(mix(n00, n10, u.x), mix(n01, n11, u.x), u.y) * 0.5 + 0.5;
}

// Three octaves, centered on 0.5: the slow color variation of the sheet.
fn tone_fbm(p: vec2f) -> f32 {
    var sum = 0.0;
    var amplitude = 1.0;
    var total = 0.0;
    var frequency = 1.0;
    for (var octave = 0; octave < 3; octave++) {
        sum += amplitude * (tone_noise(p * frequency + vec2f(17.3, 9.1) * f32(octave)) - 0.5);
        total += amplitude;
        amplitude *= 0.5;
        frequency *= 2.0;
    }
    return sum / total + 0.5;
}

// 0 = short flat grass, 1 = dense long strokes.
fn detail_region(xz: vec2f) -> f32 {
    let p = xz / max(sheet.p.detail_patch_size, 0.1);
    return smoothstep(0.32, 0.66, gradient_noise(p + 23.4) * 0.7 + gradient_noise(p * 2.7 + 5.1) * 0.3);
}

// Only rises above the ground; low parts stay flush with it.
fn terrain_height(xz: vec2f) -> f32 {
    if (sheet.p.terrain_height <= 0.0) {
        return 0.0;
    }
    let p = (xz + vec2f(sheet.p.terrain_offset_x, sheet.p.terrain_offset_z)) / max(sheet.p.terrain_size, 1.0);
    let noise = gradient_noise(p + 71.3) * 0.85 + gradient_noise(p * 2.3 + 19.1) * 0.15;
    let mound = smoothstep(0.42, 0.66, noise);
    // Along the noise's contour: winding ridges.
    let ridge = smoothstep(0.0, 1.0, 1.0 - abs(noise - 0.5) / 0.11);
    let edge = sheet.bounds.zw - abs(xz - sheet.bounds.xy);
    return sheet.p.terrain_height * mix(mound, ridge, sheet.p.terrain_ridge) * smoothstep(0.0, TERRAIN_FADE, min(edge.x, edge.y));
}

fn terrain_gradient(xz: vec2f) -> vec2f {
    let e = 0.2;
    let dx = terrain_height(xz + vec2f(e, 0.0)) - terrain_height(xz - vec2f(e, 0.0));
    let dz = terrain_height(xz + vec2f(0.0, e)) - terrain_height(xz - vec2f(0.0, e));
    return vec2f(dx, dz) / (2.0 * e);
}

// Steps toward the sun and compares the terrain with the ray.
// How far the ground lies below the edge of the terrain's shadow, in units of that edge's softness (relief_shade).
fn terrain_shadow_depth(xz: vec2f, height: f32) -> f32 {
    if (sheet.p.terrain_height <= 0.0) {
        return 0.0;
    }
    let to_light = sheet.to_light;
    // Rise of the ray per meter; a longer shadow is a lower sun.
    let climb = max(to_light.y, 0.05) / max(length(to_light.xz), 1e-3) / max(sheet.p.relief_shadow_length, 0.1);
    let direction = normalize(to_light.xz + 1e-5);
    let reach = min((sheet.p.terrain_height - height) / climb, sheet.p.terrain_size * 1.5);
    var blocked = 0.0;
    for (var i = 1; i <= TERRAIN_SHADOW_STEPS; i++) {
        let d = reach * f32(i) / f32(TERRAIN_SHADOW_STEPS);
        blocked = max(blocked, terrain_height(xz + direction * d) - height - d * climb);
    }
    return blocked / max(RELIEF_SOFTNESS * sheet.p.terrain_height, 1e-3);
}

// Depth below the shadow's edge to darkness, 0..1.
fn relief_shade(depth: f32) -> f32 {
    return smoothstep(0.0, 1.0, depth);
}

// Fixed areas missing whole tufts; sampled toward the tuft center so the edge follows the tufts.
fn sparse_mask(xz: vec2f, tuft_center: vec2f) -> f32 {
    let coverage = sheet.p.sparse_coverage;
    if (coverage <= 0.0) {
        return 0.0;
    }
    let p = mix(xz, tuft_center, 0.7) / max(sheet.p.sparse_size, 0.1);
    let noise = gradient_noise(p + 41.3) * 0.75 + gradient_noise(p * 2.3 + 7.9) * 0.25;
    let threshold = mix(0.68, 0.42, coverage);
    return smoothstep(threshold, threshold + 0.06, noise);
}

fn gust_lattice(cell: vec2i, salt: u32) -> f32 {
    return f32(pcg(bitcast<u32>(cell.x) ^ pcg(bitcast<u32>(cell.y) ^ pcg(salt)))) / 4294967295.0 * 2.0 - 1.0;
}

fn gust_noise(p: vec2f, salt: u32) -> f32 {
    let cell = floor(p);
    let i = vec2i(cell);
    let u = quintic(p - cell);
    let low = mix(gust_lattice(i, salt), gust_lattice(i + vec2i(1, 0), salt), u.x);
    let high = mix(gust_lattice(i + vec2i(0, 1), salt), gust_lattice(i + vec2i(1, 1), salt), u.x);
    return mix(low, high, u.y);
}

// Wind speed fluctuation of unit variance; octave amplitudes f^(-1/3), a turbulence spectrum of about f^(-5/3).
fn gust_signal(tau: f32, across: f32) -> f32 {
    var ratios = array<f32, 3>(1.0, 2.3, 5.1);
    let p = vec2f(tau * 2.5 / max(sheet.p.gust_period, 0.01), across / max(sheet.p.gust_front, 0.01));
    var sum = 0.0;
    var power = 0.0;
    for (var k = 0; k < 3; k++) {
        let amplitude = pow(ratios[k], -1.0 / 3.0);
        sum += amplitude * gust_noise(p * ratios[k], 11u + u32(k));
        power += amplitude * amplitude;
    }
    return sum / (0.444 * sqrt(power));
}

fn wind_dir() -> vec2f {
    return vec2f(sheet.p.wind_x, sheet.p.wind_z);
}

fn gust_strength(xz: vec2f, time: f32) -> f32 {
    let direction = wind_dir();
    let side = dot(xz, vec2f(-direction.y, direction.x));
    // The pattern moves with the wind as a whole, so fronts sweep over the grass.
    var tau = time - dot(xz, direction) / max(sheet.p.wind_speed, 0.5);
    tau += gust_noise(vec2f(side / max(sheet.p.gust_front, 0.01), tau * 0.05), 29u) * 0.12 * sheet.p.gust_period;
    // Decayed maximum of the last moments: rises fast, falls slowly.
    let release = max(sheet.p.gust_release, 0.01);
    var best = 0.0;
    for (var k = 0; k < GUST_LAGS; k++) {
        let lag = f32(k) * release * 0.6;
        best = max(best, exp(1.5 * sheet.p.gustiness * gust_signal(tau - lag, side)) * exp(-lag / release));
    }
    let load = sheet.p.gust_mean * best;
    return load / (1.0 + load);
}

fn breeze_at(xz: vec2f, time: f32) -> f32 {
    let direction = wind_dir();
    let scale = max(sheet.p.breeze_scale, 0.1);
    let wave = vec2f(dot(xz, direction), dot(xz, vec2f(-direction.y, direction.x)) * 0.5) / scale;
    let scroll = time * sheet.p.wind_speed / scale;
    return smoothstep(0.25, 0.75, gradient_noise(wave - vec2f(scroll * 0.7, 0.0)) * 0.65 + gradient_noise(wave * 2.1 + 13.7 - vec2f(scroll * 1.2, 0.0)) * 0.35);
}

fn wind_force(xz: vec2f, time: f32) -> f32 {
    let breeze = breeze_at(xz, time);
    if (sheet.p.gustiness <= 0.0) {
        return breeze * BREEZE_LEAN;
    }
    return gust_strength(xz, time) * mix(0.7, 1.15, breeze);
}

// Signed answer of the grass to the wind, a damped spring that swings past rest: the force of the last moments
// convolved with the impulse response, so there is no state to keep. Needs rebound_frequency > 0.
fn spring_response(xz: vec2f, time: f32) -> f32 {
    let zeta = clamp(sheet.p.rebound_damping, 0.05, 0.99);
    let omega0 = SHEET_TWO_PI * sheet.p.rebound_frequency;
    let omega_d = omega0 * sqrt(1.0 - zeta * zeta);
    let window = min(2.5 * SHEET_TWO_PI / omega_d, 4.0 / (zeta * omega0));
    var sum = 0.0;
    var weight_sum = 0.0;
    for (var i = 0; i < SPRING_TAPS; i++) {
        let tau = (f32(i) + 0.5) * window / f32(SPRING_TAPS);
        let weight = exp(-zeta * omega0 * tau) * sin(omega_d * tau);
        sum += weight * wind_force(xz, time - tau);
        weight_sum += weight;
    }
    return sum / weight_sum;
}

// x: cloud shadow 0..1, y: nearness to its edge.
fn cloud_shadow(xz: vec2f) -> vec2f {
    let size = max(sheet.p.cloud_size, 0.5);
    var p = (xz - sheet.cloud_offset) / size;
    p += (vec2f(gradient_noise(p * 1.3 + 17.3), gradient_noise(p * 1.3 + 61.7)) - 0.5) * 1.2;
    let noise = gradient_noise(p + 3.1) * 0.72 + gradient_noise(p * 2.3 + 9.7) * 0.28;
    // Quantile approximation: coverage is the share of the area in shadow.
    let coverage = clamp(sheet.p.cloud_coverage, 1e-4, 1.0 - 1e-4);
    let inside = noise - 0.5 - CLOUD_DEVIATION * 0.5875 * log((1.0 - coverage) / coverage);
    let edge = inside * size / CLOUD_SLOPE + (gradient_noise(xz / 0.9 + 31.9) - 0.5) * 4.0 * sheet.p.cloud_roughness;
    let softness = max(sheet.p.cloud_softness, 0.02);
    return vec2f(smoothstep(-softness, softness, edge), 1.0 - smoothstep(0.0, max(sheet.p.cloud_edge_width, 0.02), abs(edge)));
}

// Level 0..1 of the flat color patch at xz: size-weighted Voronoi over the nearest two different levels, so neighbors
// of the same level join; about 10 cm of transition at the border.
fn color_patch(xz: vec2f) -> f32 {
    let size = max(sheet.p.patch_size, 0.1);
    let warp = vec2f(gradient_noise(xz / size * 1.9 + 7.3), gradient_noise(xz / size * 1.9 + 43.1)) + vec2f(gradient_noise(xz * 2.3 + 11.7), gradient_noise(xz * 2.3 + 29.9)) - 1.0;
    let p = (xz + warp * 2.5 * sheet.p.patch_roughness) / size;
    let base = vec2i(floor(p));
    let levels = max(round(sheet.p.patch_levels), 1.0);
    var first = 1e9;
    var second = 1e9;
    var first_level = 0.0;
    var second_level = 0.0;
    for (var i = 0; i < 25; i++) {
        let cell = base + vec2i(i % 5, i / 5) - 2;
        let h = pcg(bitcast<u32>(cell.x) ^ pcg(bitcast<u32>(cell.y) ^ 77u));
        let random = vec4f(f32(h & 255u), f32((h >> 8u) & 255u), f32((h >> 16u) & 255u), f32(h >> 24u)) / 256.0;
        let scale = 1.0 + (random.z * 2.0 - 1.0) * 0.6 * sheet.p.patch_size_variation;
        let d = distance(vec2f(cell) + random.xy, p) / scale;
        let level = floor(random.w * levels);
        if (d < first) {
            if (level != first_level) {
                second = first;
                second_level = first_level;
            }
            first = d;
            first_level = level;
        } else if (level != first_level && d < second) {
            second = d;
            second_level = level;
        }
    }
    let level_scale = 1.0 / max(levels - 1.0, 1.0);
    first_level = select(0.5, first_level * level_scale, levels > 1.5);
    second_level = select(first_level, second_level * level_scale, second < 1e8);
    let edge = (second - first) * 0.5 * size;
    return mix(second_level, first_level, 0.5 + 0.5 * smoothstep(0.0, 0.1, edge));
}
