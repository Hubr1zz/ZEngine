// Real-time probes of a streamed world, before step 2 (after voxel_objects.wgsl): which rays of the probes meet a moving
// thing before what they hit when traced. Once per update, for all of its rounds (probe_gather_window.wgsl).

@group(0) @binding(7) var<storage, read> probe_list: array<u32>;
@group(0) @binding(11) var<storage, read> hits: array<u32>;
@group(0) @binding(17) var<storage, read_write> met: array<u32>;

// Rays of one invocation, as in probe_trace.wgsl: next to a thing most rays of a probe meet it.
const RAYS = 8u;

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    let parts = (gi.rays + RAYS - 1u) / RAYS;
    if (id.x >= job.count * parts) {
        return;
    }
    let entry = job.first + id.x / parts;
    let first_ray = id.x % parts * RAYS;
    let index = probe_list[entry * 3u + 2u];
    if (index == NO_PROBE) {
        return;
    }
    let rotation = normalize(vec4f(unpack2x16snorm(probe_list[entry * 3u]), unpack2x16snorm(probe_list[entry * 3u + 1u])));
    let origin = gi.probe_origin + vec3f(probe_cell(index)) * gi.probe_spacing;
    for (var r = first_ray; r < min(first_ray + RAYS, gi.rays); r++) {
        let hit = hits[entry * gi.rays + r];
        var result = MET_NOTHING;
        if (hit != HIT_BACK) {
            let direction = rotate(rotation, fibonacci(r));
            var closest = 1e5;
            if (hit != HIT_NOTHING) {
                closest = distance_to(hit, origin, direction);
            }
            for (var i = 0u; i < gi.object_count; i++) {
                let next = object_trace(i, origin, direction, closest, false);
                if (next.surfel != NO_SURFEL) {
                    closest = next.distance;
                    result = next.surfel | (i << MET_OBJECT) | select(0u, MET_FRONT, next.front);
                }
            }
        }
        met[entry * gi.rays + r] = result;
    }
}
