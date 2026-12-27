// Dressing foliage helpers shared by geometry_foliage.wgsl and shadow_foliage.wgsl (prepended after common.wgsl).
// Vertex color of a foliage card: r = sway weight (0 at the anchor), g = phase 0..1, b = luminance multiplier x 0.5.

// Side of a card or blade that the camera sees: its true direction, not the bent shading normal, which says nothing about where
// a light behind it is. For gbuffer.material (brush_axis_pack) of materials with transmission. Call it outside of branches.
fn foliage_side(world: vec3f) -> vec3f {
    let to_eye = frame.camera_pos - world;
    let n = cross(dpdx(world), dpdy(world));
    let size = length(n);
    if (size < 1e-12) {
        return normalize(to_eye);
    }
    return n * (select(-1.0, 1.0, dot(n, to_eye) >= 0.0) / size);
}

// Wind offset of a foliage vertex at time t: a main sway along wind.xy (world x, z) with a slower gust envelope and a
// smaller cross-wind wobble; amplitude wind.z x material wind x sway weight. Deterministic in t (frame counter).
fn foliage_wind(world: vec3f, weight: f32, phase: f32, strength: f32, t: f32) -> vec3f {
    if (weight <= 0.0 || strength <= 0.0) {
        return vec3f(0.0);
    }
    let dir = normalize(vec3f(frame.wind.x, 0.0, frame.wind.y) + vec3f(1e-5, 0.0, 0.0));
    let perp = vec3f(-dir.z, 0.0, dir.x);
    let speed = frame.wind.w;
    let p = phase * 6.2831853 + dot(world.xz, vec2f(0.37, 0.23));
    let gust = 0.5 + 0.5 * sin(t * speed * 0.21 + world.x * 0.07 + world.z * 0.05);
    let sway = sin(t * speed + p) * 0.7 + sin(t * speed * 2.31 + p * 1.7) * 0.3;
    let side = sin(t * speed * 1.37 + p * 2.3) * 0.35;
    return (dir * (sway * (0.6 + 0.4 * gust) + 0.4 * gust) + perp * side) * (strength * weight);
}

// Interleaved gradient noise moved per TAA frame (same as scene_common.wgsl frame_ign): dithers the alpha cutoff so TAA
// resolves soft card edges.
fn foliage_noise(p: vec2f) -> f32 {
    let q = p + 5.588238 * f32(frame.frame_index % 64u);
    return fract(52.9829189 * fract(dot(q, vec2f(0.06711056, 0.00583715))));
}
