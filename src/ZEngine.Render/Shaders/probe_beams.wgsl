// Real-time probes, between step 2 and 3: what the fog in the beams of lamps (light.scatter_*) sends to every probe, as the
// picture sees it (froxel_inject.wgsl) but the same in all directions. Once per update, for all of its rounds. After
// probe_beams_scene.wgsl, or voxel_objects.wgsl and probe_beams_window.wgsl.

@group(0) @binding(7) var<storage, read> probe_list: array<u32>;
@group(0) @binding(11) var<storage, read> hits: array<u32>;
// Per brick of the world's voxels the light in its air (voxel_beams.wgsl), IN_SURFACE where something stands in it.
@group(0) @binding(18) var<storage, read> beam_light: array<f32>;
// L1 coefficients per probe, before the factor of the sphere's area over the rays (probe_gather.wgsl).
@group(0) @binding(19) var<storage, read_write> beams_seen: array<vec4f>;

// Rays of a probe that look at the fog, some of those that look at the surfaces: it is smooth. A workgroup is one probe:
// all its rays in one invocation would leave most of the GPU waiting for a few long ones.
const FOG_RAYS = 128u;
const GROUP = 64u;

// Per invocation the coefficients of its rays, and their number.
var<workgroup> parts: array<vec4f, GROUP>;
var<workgroup> counts: array<f32, GROUP>;

// How far the light of the air next to it reaches into bricks with a surface (bricks).
const BEAM_CARRY = 2.0;

fn fog_extinction(y: f32) -> f32 {
    return gi.fog_density + gi.fog_height_density * exp(clamp(-(y - gi.fog_height_base) * gi.fog_height_falloff, -30.0, 30.0));
}

// Radiance of the beams between origin and max_distance (m). Air on both sides of a surface shares a brick, so there the
// light is that of the clear brick the ray comes from, or first gets to: none comes through a wall.
fn beams_along(origin: vec3f, direction: vec3f, max_distance: f32) -> f32 {
    let grid = world_grid();
    let size = gi.voxel_size * 4.0;
    let dir = select(direction, vec3f(1e-7), abs(direction) < vec3f(1e-7));
    let inverse = 1.0 / dir;
    let t0 = (gi.beam_low - origin) * inverse;
    let t1 = (gi.beam_high - origin) * inverse;
    let lows = min(t0, t1);
    let highs = max(t0, t1);
    let near = max(max(lows.x, lows.y), max(lows.z, 0.0));
    let far = min(min(highs.x, highs.y), min(highs.z, max_distance));
    if (near >= far) {
        return 0.0;
    }
    let o = (origin - gi.voxel_origin) / size;
    let pace = dir / size;
    let last = vec3i(gi.tops * 16u) - vec3i(1);
    let forward = vec3f(dir > vec3f(0.0));
    var depth = near * fog_extinction(origin.y + dir.y * near * 0.5);
    var cell = clamp(vec3i(floor(o + pace * near)), vec3i(0), last);
    var t = near;
    var light = 0.0;
    var air = 0.0;
    var carry = 0.0; // how much further air is known (m)
    var waiting = 0.0;
    for (var i = 0; i < 1024; i++) {
        let borders = (vec3f(cell) + forward - o) / pace;
        let exit = min(min(borders.x, min(borders.y, borders.z)), far);
        var way = max(exit - t, 0.0);
        let c = vec3u(cell) * 4u;
        let found = beam_light[brick_place(c, top_place(grid, c))];
        if (found >= 0.0) {
            air = found;
            carry = BEAM_CARRY * size;
            way += waiting;
            waiting = 0.0;
        } else if (carry > 0.0) {
            carry -= way;
        } else {
            waiting = min(waiting + way, BEAM_CARRY * size);
            air = 0.0;
        }
        let more = way * fog_extinction(origin.y + dir.y * t);
        light += air * exp(-depth) * (1.0 - exp(-more));
        depth += more;
        if (exit >= far) {
            break;
        }
        t = max(t, exit);
        cell += select(vec3i(0), vec3i(sign(dir)), borders == vec3f(exit));
        if (any(cell < vec3i(0)) || any(cell > last)) {
            break;
        }
    }
    return light;
}

@compute @workgroup_size(GROUP)
fn cs_main(@builtin(workgroup_id) group: vec3u, @builtin(local_invocation_index) lane: u32) {
    let entry = job.first + group.x;
    let index = probe_list[entry * 3u + 2u];
    let is_probe = group.x < job.count && index != NO_PROBE;
    let stride = max(gi.rays / FOG_RAYS, 1u);
    var sum = vec4f(0.0);
    var count = 0.0;
    if (is_probe) {
        let rotation = normalize(vec4f(unpack2x16snorm(probe_list[entry * 3u]), unpack2x16snorm(probe_list[entry * 3u + 1u])));
        let origin = gi.probe_origin + vec3f(probe_cell(index)) * gi.probe_spacing;
        for (var r = stride / 2u + lane * stride; r < gi.rays; r += GROUP * stride) {
            count += 1.0;
            let hit = hits[entry * gi.rays + r];
            if (hit == HIT_BACK) {
                continue;
            }
            let direction = rotate(rotation, fibonacci(r));
            var end = 1e5;
            if (hit < HIT_FAR) {
                end = distance_to(hit, origin, direction);
            }
            sum += vec4f(SH_Y0, SH_Y1 * direction) * beams_before(entry * gi.rays + r, origin, direction, end);
        }
    }
    parts[lane] = sum;
    counts[lane] = count;
    workgroupBarrier();
    if (lane != 0u || !is_probe) {
        return;
    }
    sum = vec4f(0.0);
    count = 0.0;
    for (var i = 0u; i < GROUP; i++) {
        sum += parts[i];
        count += counts[i];
    }
    beams_seen[index] = sum * (f32(gi.rays) / count);
}
