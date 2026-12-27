// What the water surface (water.wgsl) mirrors with water.reflection on, in place of water_sky.wgsl: the scene drawn by
// PlanarReflection, flipped left to right, fogged from the water on.
@group(1) @binding(7) var reflection_tex: texture_2d<f32>;

fn water_fresnel(cos_v: f32) -> f32 {
    return mix(pow(1.0 - cos_v, 5.0), 1.0, water.reflection.y);
}

// The mirrored scene at this pixel. A tilt of the surface moves the reflected point along the tilt; the move is made at the
// surface and projected, so it shrinks with the distance.
fn water_surroundings(v: VsOut, n: vec3f) -> vec3f {
    let moved = v.world + vec3f(n.x, 0.0, n.z) * water.reflection.z;
    let shift = clip_uv(frame.view_proj_nojitter * vec4f(moved, 1.0)) - clip_uv(v.clip_now);
    let uv = v.clip.xy / frame.viewport + shift;
    return textureSampleLevel(reflection_tex, froxel_sampler, vec2f(1.0 - uv.x, uv.y), 0.0).rgb;
}

// The mirrored scene has its own light and dark, which the rings of rain move about.
fn water_ring_mirror(calm: f32, up: f32) -> f32 {
    return 1.0;
}
