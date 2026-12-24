// Grass sheet step 4 (GrassSheetBladesPass): at most one blade per world grid cell around the camera. Position and
// randoms come from the cell alone, so the grass stays put when the camera moves. Blades near the camera go to the front
// of the buffer (7 segments), the rest behind near_capacity (3 segments); the counts are the instance counts of the two
// indirect draws, clamped by cs_clamp. sheet_common.wgsl, sheet_blade.wgsl and sheet_root.wgsl are prepended.

@group(0) @binding(0) var<uniform> sheet: GrassSheet;
@group(0) @binding(1) var field_tex: texture_2d<f32>;
@group(0) @binding(2) var land_tex: texture_2d<f32>;
@group(0) @binding(3) var mask_tex: texture_2d<f32>;
@group(0) @binding(4) var tuft_tex: texture_2d<f32>;
@group(0) @binding(5) var shape_tex: texture_2d<f32>;
@group(0) @binding(6) var field_sampler: sampler;
@group(0) @binding(7) var<storage, read_write> blades: array<Blade>;
@group(0) @binding(8) var<storage, read_write> draws: array<atomic<u32>, 10>;  // two DrawIndexedIndirect records

const NEAR_COUNT = 1u;
const FAR_COUNT = 6u;

fn next_random(state: ptr<function, u32>) -> f32 {
    *state = pcg(*state);
    return f32(*state >> 8u) / 16777216.0;
}

// Root and tip both outside the same side.
fn outside_view(root: vec3f, height: f32) -> bool {
    let a = sheet.view_proj * vec4f(root, 1.0);
    let b = sheet.view_proj * vec4f(root + vec3f(0.0, height, 0.0), 1.0);
    if (max(a.w, b.w) < -1.0) {
        return true;
    }
    let limit_a = a.w + sheet.cull_margin;
    let limit_b = b.w + sheet.cull_margin;
    return any((a.xy > limit_a) & (b.xy > limit_b)) || any((a.xy < -limit_a) & (b.xy < -limit_b));
}

fn unit(angle: f32) -> vec2f {
    return vec2f(cos(angle), sin(angle));
}

@compute @workgroup_size(8, 8)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    let cell = sheet.min_cell + vec2i(id.xy);
    var state = pcg(bitcast<u32>(cell.x) ^ pcg(bitcast<u32>(cell.y) ^ pcg(101u)));
    let jitter_x = next_random(&state);
    let jitter_y = next_random(&state);
    let xz = (vec2f(cell) + vec2f(jitter_x, jitter_y)) * sheet.p.blade_spacing;
    let boundary = sheet.bounds.zw - abs(xz - sheet.bounds.xy);
    let edge = min(boundary.x, boundary.y);
    let d = distance(xz, sheet.camera.xz);
    if (edge <= 0.0 || d > sheet.p.blade_radius) {
        return;
    }

    // Thinner with distance; most cells end here, before any texture read.
    let density = min(1.0, sheet.p.blade_full_radius / max(d, 0.01));
    var keep = density * (1.0 - smoothstep(0.8 * sheet.p.blade_radius, sheet.p.blade_radius, d));
    let selection = next_random(&state);
    if (selection >= keep) {
        return;
    }
    let terrain = sample_land(xz).x;
    let root = vec3f(xz.x, sheet.ground_y + terrain, xz.y);
    if (outside_view(root, sheet.p.canopy_height * sheet.p.blade_length * mix(1.0, SHAPE_RANGE, sheet.p.blade_length_variation))) {
        return;
    }
    let coord = field_coord(xz);
    let tuft = textureLoad(tuft_tex, coord, 0);
    let tuft_center = sheet.field.xy + (vec2f(coord) + 0.5) * sheet.field.w + tuft.xy;
    let shape = textureLoad(shape_tex, coord, 0);
    keep *= (1.0 - sparse_mask(xz, tuft_center) * SPARSE_DEPTH) * (1.0 - shape.z);
    if (selection >= keep) {
        return;
    }

    // A blade that only just qualifies starts at length zero, so none pops up while the camera moves.
    let grow = sheet_saturate((keep - selection) / (0.15 * keep));
    let random = next_random(&state);
    let random2 = next_random(&state);
    var blade: Blade;
    blade.root = root;
    blade.random = random;
    blade.length = sheet.p.canopy_height * sheet.p.blade_length * mix(1.0, shape.x * SHAPE_RANGE, sheet.p.blade_length_variation) * (1.0 - sheet.p.blade_length_variation * 0.5 * random) * smoothstep(0.0, max(sheet.p.edge_fade, 1e-3), edge) * grow;
    // Wider where thinner, to keep the coverage; at least about a pixel, against flicker.
    let half_width = sheet.p.blade_half_width * mix(1.0, clamp(shape.y * SHAPE_RANGE, 0.5, 1.5), 0.5) / pow(max(density, 1e-3), 0.8);
    blade.half_width = max(half_width, 0.6 * d * sheet.pixel_scale);
    if (shape.w >= 0.5) {
        // A fixed number of gold blades per group: the chance rises where the grass gets thinner.
        let group_radius = GOLD_GROUP_SPACING * GROUP_RADIUS;
        let chance = sheet.p.gold_per_tuft * sheet.p.blade_spacing * sheet.p.blade_spacing / (3.14159265 * group_radius * group_radius * density);
        if (next_random(&state) < chance) {
            blade.random += 1.0;
            blade.length *= mix(1.0, sheet.p.gold_height, 0.5);
        }
    }

    // Own curve + lean with the wind + flutter; a negative lean bends upwind.
    let wind_direction = wind_dir();
    let across = vec2f(-wind_direction.y, wind_direction.x);
    let lean = sample_field(xz).y;
    let fan = normalize(xz - tuft_center + 1e-4);
    let rest_direction = normalize(mix(unit(random * SHEET_TWO_PI), unit(tuft.z * SHEET_TWO_PI) * 0.6 + fan * 0.6, sheet.p.blade_tuft_cohesion) + 1e-4);
    let rest = rest_direction * sheet.p.blade_rest_bend * mix(0.5, 1.3, random);
    let wind = wind_direction * lean * sheet.p.blade_wind_bend * mix(0.8, 1.2, random2);
    let strength = sheet.p.blade_flutter * (0.15 + abs(lean));
    let flutter = wind_direction * sin(sheet.time * 5.0 + random * SHEET_TWO_PI * 0.35 - dot(xz, wind_direction) * 2.2) * strength + across * sin(sheet.time * 3.7 + random2 * SHEET_TWO_PI) * strength * 0.5;
    let bend = rest * (1.0 - 0.6 * sheet_saturate(lean)) + wind + flutter;
    blade.bend = bend * min(1.0, 2.2 / max(length(bend), 1e-4));

    var slot: u32;
    if (d < sheet.p.blade_full_radius) {
        slot = atomicAdd(&draws[NEAR_COUNT], 1u);
        if (slot >= sheet.near_capacity) {
            return;
        }
    } else {
        slot = atomicAdd(&draws[FAR_COUNT], 1u);
        if (slot >= sheet.far_capacity) {
            return;
        }
        slot += sheet.near_capacity;
    }
    let shade = root_shading(xz, random);
    blade.shade0 = vec4f(shade.tone, shade.shadow, shade.back, shade.lit);
    blade.interior_patch = pack2x16unorm(vec2f(shade.interior, shade.patch_level));
    blade.path = shade.path;
    blade.canopy_y = shade.canopy_y;
    blade.relief = shade.relief;
    blades[slot] = blade;
}

@compute @workgroup_size(1)
fn cs_clamp() {
    atomicMin(&draws[NEAR_COUNT], sheet.near_capacity);
    atomicMin(&draws[FAR_COUNT], sheet.far_capacity);
}
