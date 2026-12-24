// probe_beams.wgsl for a whole scene.

fn beams_before(ray: u32, origin: vec3f, direction: vec3f, end: f32) -> f32 {
    return beams_along(origin, direction, end);
}
