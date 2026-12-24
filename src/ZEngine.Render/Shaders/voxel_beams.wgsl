// Real-time probes, before step 2: the light of the lamps with a beam (light.scatter_*) in the air of every brick, as a
// share of what the fog there sends on (after voxel_gi_common.wgsl, in a streamed world voxel_objects.wgsl, and
// voxel_beams_scene.wgsl or voxel_beams_window.wgsl). Lamps as in froxel_inject.wgsl, their shadows by rays through the voxels.

@group(0) @binding(18) var<storage, read_write> beam_light: array<f32>;

// Points of a brick, on four different heights along every axis.
const POINTS = 4u;
const POINT_PLACES = array<vec3f, 4>(vec3f(0.125, 0.375, 0.625), vec3f(0.375, 0.875, 0.125), vec3f(0.625, 0.125, 0.875), vec3f(0.875, 0.625, 0.375));
const IN_SURFACE = -1.0;

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    if (id.x >= job.count) {
        return;
    }
    let brick = job.first + id.x;
    if ((occupancy[brick * 3u] | occupancy[brick * 3u + 1u]) != 0u) {
        beam_light[brick] = IN_SURFACE;
        return;
    }
    let size = gi.voxel_size * 4.0;
    let cell = top_cell(brick >> 12u) * 16u + ((vec3u(brick) >> vec3u(0u, 4u, 8u)) & vec3u(15u));
    var sum = 0.0;
    for (var k = 0u; k < POINTS; k++) {
        let p = gi.voxel_origin + (vec3f(cell) + POINT_PLACES[k]) * size;
        for (var i = 0u; i < gi.beam_count; i++) {
            let light = gi.beams[i];
            // Next to the lamp the points stand for the whole brick.
            let a = arrival_in_air(light, p, size * size / 16.0);
            if (a.irradiance > 0.0) {
                sum += a.irradiance * light.share_open * lit_share(p, a);
            }
        }
    }
    beam_light[brick] = sum / f32(POINTS) * gi.beam_scale / (4.0 * PI);
}
