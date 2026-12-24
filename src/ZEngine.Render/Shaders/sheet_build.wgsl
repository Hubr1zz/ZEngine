// Grass sheet step 2 (GrassSheetFieldPass): per texel the nearest tuft, its shape, clouds and color patches, and the
// state of the sheet: height, lean, squeeze in front of a gust. Two kinds of gaps open in it: gusts (arcs moving with
// the wind, deepest in the middle, a squeezed band ahead of them) and sparse areas (fixed, hardly visible until the wind
// blows the grass around them down). sheet_common.wgsl is prepended.

@group(0) @binding(0) var<uniform> sheet: GrassSheet;
@group(0) @binding(1) var wind_in: texture_2d<f32>;
@group(0) @binding(2) var state_out: texture_storage_2d<rgba32float, write>;  // x height, y lean, z squeeze
@group(0) @binding(3) var tuft_out: texture_storage_2d<rgba16float, write>;   // xy tuft center - texel center, z random, w radius
@group(0) @binding(4) var shape_out: texture_storage_2d<rgba8unorm, write>;   // tuft_shape
@group(0) @binding(5) var mask_out: texture_storage_2d<rgba8unorm, write>;    // xy cloud_shadow, z color_patch

fn cell_hash(cell: vec2i, salt: u32) -> f32 {
    return f32(pcg(bitcast<u32>(cell.x) ^ pcg(bitcast<u32>(cell.y) ^ pcg(salt))) & 0xFFFFFFu) / 16777215.0;
}

// Radius-weighted Voronoi: xy center, z random, w radius.
fn nearest_tuft(xz: vec2f) -> vec4f {
    let size = max(sheet.p.tuft_size, sheet.field.w * 1.5);
    let base = vec2i(floor(xz / size));
    var best = 1e9;
    var result = vec4f(0.0);
    for (var y = -1; y <= 1; y++) {
        for (var x = -1; x <= 1; x++) {
            let cell = base + vec2i(x, y);
            let center = (vec2f(cell) + vec2f(cell_hash(cell, 7u), cell_hash(cell, 8u))) * size;
            let scale = 1.0 + (cell_hash(cell, 10u) * 2.0 - 1.0) * sheet.p.tuft_size_variation;
            let d = distance(center, xz) / scale;
            if (d < best) {
                best = d;
                result = vec4f(center, cell_hash(cell, 9u), 0.5 * size * scale);
            }
        }
    }
    return result;
}

// 1 inside small round groups scattered over a world grid.
fn group_mask(xz: vec2f, spacing: f32, chance: f32, salt: u32) -> f32 {
    let cell = vec2i(floor(xz / spacing));
    if (cell_hash(cell, salt + 2u) > chance - 1e-6) {
        return 0.0;
    }
    let center = mix(vec2f(GROUP_RADIUS), vec2f(1.0 - GROUP_RADIUS), vec2f(cell_hash(cell, salt), cell_hash(cell, salt + 1u)));
    return step(distance(fract(xz / spacing), center), GROUP_RADIUS);
}

// x length factor, y width factor (both / SHAPE_RANGE), z share of removed blades, w 1 = group of gold blades.
fn tuft_shape(center: vec2f, random: f32) -> vec4f {
    let random2 = fract(random * 37.19 + 0.41);
    let random3 = fract(random * 71.93 + 0.23);
    var region = detail_region(center);
    if (sheet.p.terrain_height > 0.0) {
        // Ridges always carry long grass.
        region = max(region, smoothstep(0.55, 0.9, terrain_height(center) / sheet.p.terrain_height));
    }
    let size = sheet_saturate(region * 0.75 + random2 * 0.35);
    var height = mix(1.0 - sheet.p.detail_size_variation, 1.0, size);
    var width = mix(1.0 - WIDTH_VARIATION, 1.0, random3) * height;
    let tall = group_mask(center, TALL_GROUP_SPACING, sheet.p.detail_tall_chance, 31u);
    height = mix(height, sheet.p.detail_tall_height, tall);
    width = mix(width, TALL_WIDTH, tall);
    let cull = 1.0 - (1.0 - sheet_saturate(sheet.p.tuft_cull)) * (1.0 - sheet.p.detail_patch_cull * (1.0 - region) * (1.0 - tall));
    let gold = group_mask(center, GOLD_GROUP_SPACING, sheet.p.gold_tuft_chance, 51u);
    return vec4f(height / SHAPE_RANGE, width / SHAPE_RANGE, cull, gold);
}

// x lean, y press, z squeeze ahead of the front.
fn evaluate_gusts(xz: vec2f) -> vec3f {
    var result = vec3f(0.0);
    let falloff_end = exp(-sheet.p.gust_falloff);
    for (var i = 0u; i < sheet.gust_count; i++) {
        let shape = sheet.gust_shapes[i];
        let motion = sheet.gust_motions[i];
        let rel = xz - shape.xy;
        let side = dot(rel, vec2f(-motion.y, motion.x));
        let x = side / max(shape.z, 0.01);
        if (abs(x) >= 1.0 || shape.w <= 0.0) {
            continue;
        }
        // The middle leads, the ends trail; behind > 0 = the gust has passed.
        let lateral = 1.0 - x * x;
        let wobble = (gradient_noise(vec2f(side * 0.6 + motion.w, motion.w * 1.7)) * 2.0 - 1.0) * sheet.p.gust_wobble;
        let behind = -sheet.p.gust_bow * shape.z * x * x + wobble - dot(rel, motion.xy);
        let thickness = max(motion.z * sqrt(lateral), 0.1);
        if (behind < -SQUEEZE_WIDTH || behind > thickness) {
            continue;
        }
        let amplitude = lateral * lateral * shape.w;
        let wall = smoothstep(0.0, sheet.p.gust_edge_width, behind);
        let press = wall * (exp(-sheet.p.gust_falloff * sheet_saturate(behind / thickness)) - falloff_end) / (1.0 - falloff_end);
        let squeeze = smoothstep(-SQUEEZE_WIDTH, 0.0, behind) * (1.0 - wall);
        // The press fades faster to the sides than the lean: only the middle really opens.
        result = max(result, vec3f(amplitude * press, amplitude * sqrt(amplitude) * press, amplitude * squeeze));
    }
    return result;
}

fn sample_wind(uv: vec2f) -> f32 {
    let size = vec2i(textureDimensions(wind_in));
    let h = uv * vec2f(size) - 0.5;
    let base = vec2i(floor(h));
    let f = h - floor(h);
    let top = mix(textureLoad(wind_in, clamp(base, vec2i(0), size - 1), 0).x, textureLoad(wind_in, clamp(base + vec2i(1, 0), vec2i(0), size - 1), 0).x, f.x);
    let bottom = mix(textureLoad(wind_in, clamp(base + vec2i(0, 1), vec2i(0), size - 1), 0).x, textureLoad(wind_in, clamp(base + vec2i(1, 1), vec2i(0), size - 1), 0).x, f.x);
    return mix(top, bottom, f.y);
}

@compute @workgroup_size(8, 8)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    if (any(id.xy >= vec2u(sheet.resolution))) {
        return;
    }
    let xz = sheet.field.xy + (vec2f(id.xy) + 0.5) * sheet.field.w;
    let tuft = nearest_tuft(xz);
    textureStore(tuft_out, id.xy, vec4f(tuft.xy - xz, tuft.zw));
    textureStore(shape_out, id.xy, tuft_shape(tuft.xy, tuft.z));
    textureStore(mask_out, id.xy, vec4f(cloud_shadow(xz), color_patch(xz), 0.0));

    // Sampled toward the tuft center, so gaps have ragged tuft-shaped edges.
    let gust = evaluate_gusts(mix(xz, tuft.xy, GUST_TUFT_SNAP));
    var breeze: f32;
    var lean: f32;
    if (sheet.p.gustiness > 0.0 || sheet.p.rebound_frequency > 0.0) {
        // The lean keeps its sign (blades spring back upwind); the height only follows the downwind part.
        let response = sample_wind((vec2f(id.xy) + 0.5) / f32(sheet.resolution));
        breeze = sheet_saturate(select(response / BREEZE_LEAN, response, sheet.p.gustiness > 0.0));
        lean = clamp(gust.x + response, -0.5, 1.0);
    } else {
        breeze = breeze_at(xz, sheet.time);
        lean = sheet_saturate(gust.x + breeze * BREEZE_LEAN);
    }
    let sparse_open = sparse_mask(xz, tuft.xy) * mix(SPARSE_REST_OPEN, 1.0, sheet_saturate(gust.x * 1.5 + breeze * 0.15));
    let lowered = sheet.p.breeze_height * breeze + sheet.p.gust_press_depth * gust.y + SPARSE_DEPTH * sparse_open;
    var height = sheet.p.canopy_height * max(0.08, 1.0 - lowered + SQUEEZE_RISE * gust.z);
    let edge = sheet.bounds.zw - abs(xz - sheet.bounds.xy);
    height *= smoothstep(0.0, max(sheet.p.edge_fade, 1e-3), min(edge.x, edge.y));
    textureStore(state_out, id.xy, vec4f(height, lean, gust.z, 0.0));
}
