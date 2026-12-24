// voxel_beams.wgsl for a whole scene.

fn lit_share(p: vec3f, a: Arrival) -> f32 {
    return select(1.0, 0.0, is_walled(p, a));
}
