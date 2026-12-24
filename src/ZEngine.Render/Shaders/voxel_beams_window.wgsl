// voxel_beams.wgsl for the window of a streamed world: moving things stand in the beams too.

fn lit_share(p: vec3f, a: Arrival) -> f32 {
    if (is_walled(p, a)) {
        return 0.0;
    }
    return 1.0 - object_shadow(p, a.direction, a.distance - SHADOW_OFFSET);
}
