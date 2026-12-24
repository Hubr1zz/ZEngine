// Real-time probes of a streamed world, before the window moves: rays that hit a surfel outside of the part that stays hit
// nothing from now on (HIT_NOTHING), because its place will hold another one. probe_trace.wgsl then follows them further.

@group(0) @binding(7) var<storage, read> probe_list: array<u32>;
@group(0) @binding(11) var<storage, read_write> hits: array<u32>;

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    if (id.x >= job.count) {
        return;
    }
    let entry = job.first + id.x;
    if (probe_list[entry * 3u + 2u] == NO_PROBE) {
        return;
    }
    for (var r = 0u; r < gi.rays; r++) {
        let hit = hits[entry * gi.rays + r];
        if (hit >= HIT_FAR) {
            continue;
        }
        let middle = gi.voxel_origin + (vec3f(top_cell(surfels[hit].voxel >> 18u)) + 0.5) * 64.0 * gi.voxel_size;
        if (any(middle < gi.kept_low) || any(middle > gi.kept_high)) {
            hits[entry * gi.rays + r] = HIT_NOTHING;
        }
    }
}
