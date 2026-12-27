// What the water surface (water.wgsl) mirrors without a planar reflection: the background color.

fn water_fresnel(cos_v: f32) -> f32 {
    return 0.02 + 0.98 * pow(1.0 - cos_v, 5.0);
}

fn water_surroundings(v: VsOut, n: vec3f) -> vec3f {
    return frame.clear_color;
}

fn water_sky_height(up: f32) -> f32 {
    return mix(0.45, 1.12, smoothstep(0.02, 0.62, up));
}

// Factor on the mirrored light where a ring of rain turns the mirrored direction from height `calm` to `up`: the
// background has one color, a real sky is darker towards the horizon.
fn water_ring_mirror(calm: f32, up: f32) -> f32 {
    return water_sky_height(up) / water_sky_height(calm);
}
