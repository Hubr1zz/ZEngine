// Grass sheet step 3 (GrassSheetFieldPass): smooths the state a little, marches it toward the sun for the thickness of
// grass the light crosses and for the sheet's own shadow, and adds the terrain. sheet_common.wgsl is prepended.

@group(0) @binding(0) var<uniform> sheet: GrassSheet;
@group(0) @binding(1) var state_in: texture_2d<f32>;
@group(0) @binding(2) var field_out: texture_storage_2d<rgba32float, write>;  // x height with terrain, y lean, z light path (m), w tone offset
@group(0) @binding(3) var land_out: texture_storage_2d<rgba16float, write>;   // x terrain height, yz slope, w depth in relief shadow (relief_shade)

const LIGHT_PATH_STEPS = 8;
const RING_TAPS = 8;
const RELIEF_SHADOW_STEPS = 6;

fn load_state(coord: vec2i) -> vec4f {
    return textureLoad(state_in, clamp(coord, vec2i(0), vec2i(i32(sheet.resolution) - 1)), 0);
}

// Bilinear by hand: rgba32float is not filterable without an optional device feature.
fn sample_height(position: vec2f) -> f32 {
    let h = position - 0.5;
    let base = vec2i(floor(h));
    let f = h - floor(h);
    let top = mix(load_state(base).x, load_state(base + vec2i(1, 0)).x, f.x);
    let bottom = mix(load_state(base + vec2i(0, 1)).x, load_state(base + vec2i(1, 1)).x, f.x);
    return mix(top, bottom, f.y);
}

@compute @workgroup_size(8, 8)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    if (any(id.xy >= vec2u(sheet.resolution))) {
        return;
    }
    let coord = vec2i(id.xy);
    let texel = sheet.field.w;
    let canopy = sheet.p.canopy_height;
    let state = load_state(coord) * 0.4 + 0.15 * (load_state(coord + vec2i(1, 0)) + load_state(coord - vec2i(1, 0)) + load_state(coord + vec2i(0, 1)) + load_state(coord - vec2i(0, 1)));
    let height = state.x;

    let position = vec2f(id.xy) + 0.5;
    let light = sheet.to_light;
    let climb = max(light.y, 0.15);
    let step_height = max(canopy, 0.01) / f32(LIGHT_PATH_STEPS);
    let step_texels = light.xz / climb * step_height / texel;
    var path = 0.0;
    for (var i = 1; i <= LIGHT_PATH_STEPS; i++) {
        path += sheet_saturate((sample_height(position + step_texels * f32(i)) - height) / step_height - f32(i) + 0.5);
    }
    path *= step_height / climb;

    var ring = 0.0;
    for (var j = 0; j < RING_TAPS; j++) {
        let angle = f32(j) * SHEET_TWO_PI / f32(RING_TAPS);
        let radius = select(0.25, 0.45, (j & 1) != 0);
        ring += sample_height(position + vec2f(cos(angle), sin(angle)) * radius / texel);
    }
    let ridge = clamp(height - ring / f32(RING_TAPS), -0.15, 0.15);

    // The sheet's own shadow: gaps and pressed grass behind taller grass toward the sun.
    let cast_climb = climb / max(sheet.p.relief_shadow_length, 0.1);
    let cast_step = light.xz / cast_climb * canopy / f32(RELIEF_SHADOW_STEPS) / texel;
    var blocked = 0.0;
    for (var k = 1; k <= RELIEF_SHADOW_STEPS; k++) {
        blocked = max(blocked, sample_height(position + cast_step * f32(k)) - height - canopy * f32(k) / f32(RELIEF_SHADOW_STEPS));
    }
    let grass_shadow = blocked / max(RELIEF_SOFTNESS * canopy, 1e-3);

    let xz = sheet.field.xy + position * texel;
    let terrain = terrain_height(xz);
    textureStore(land_out, id.xy, vec4f(terrain, terrain_gradient(xz), max(grass_shadow, terrain_shadow_depth(xz, terrain))));
    textureStore(field_out, id.xy, vec4f(height + terrain, state.y, path, ridge * RIDGE_TONE + state.z * SQUEEZE_TONE));
}
