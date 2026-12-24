// Depth-pyramid occlusion test shared by instance_cull.wgsl (S5) and mesh_cull.wgsl. The including shader declares the
// pyramid as `hiz: texture_2d<f32>` (hiz.wgsl levels: max depth, level 0 = ceil(w / 2) x ceil(h / 2)).
// CPU mirror: InstanceCullMath.HizOccluded.

// True when the sphere (c, r) lies behind the pyramid's max depth over its whole screen footprint under view_proj;
// hiz_size is the full-resolution depth size the pyramid was built from, hiz_levels its level count.
fn hiz_occluded(c: vec3f, r: f32, view_proj: mat4x4f, hiz_size: vec2f, hiz_levels: u32) -> bool {
    var lo = vec3f(3.4e38);
    var hi = vec3f(-3.4e38);
    for (var k = 0u; k < 8u; k++) {
        let corner = c + vec3f(select(-r, r, (k & 1u) != 0u), select(-r, r, (k & 2u) != 0u), select(-r, r, (k & 4u) != 0u));
        let clip = view_proj * vec4f(corner, 1.0);
        if (clip.w <= 1e-4) {
            return false;
        }
        let ndc = clip.xyz / clip.w;
        lo = min(lo, ndc);
        hi = max(hi, ndc);
    }
    if (lo.z < 0.0) {
        return false;
    }
    let w = hiz_size.x;
    let h = hiz_size.y;
    var px0 = (lo.x * 0.5 + 0.5) * w;
    var px1 = (hi.x * 0.5 + 0.5) * w;
    var py0 = (0.5 - hi.y * 0.5) * h;
    var py1 = (0.5 - lo.y * 0.5) * h;
    if (px1 < 0.0 || py1 < 0.0 || px0 > w || py0 > h) {
        return false;
    }
    px0 = clamp(px0, 0.0, w - 1.0);
    px1 = clamp(px1, 0.0, w - 1.0);
    py0 = clamp(py0, 0.0, h - 1.0);
    py1 = clamp(py1, 0.0, h - 1.0);
    let size = max(px1 - px0, py1 - py0);
    var level = u32(max(ceil(log2(max(size, 1.0))) - 1.0, 0.0));
    level = min(level, hiz_levels - 1u);
    let scale = 1.0 / f32(2u << level);
    // Logical level size: the ceil chain of the full-resolution size (the texture itself is padded).
    var dims = vec2u(hiz_size);
    for (var k = 0u; k <= level; k++) {
        dims = (dims + 1u) / 2u;
    }
    let x0 = min(u32(px0 * scale), dims.x - 1u);
    let x1 = min(u32(px1 * scale), dims.x - 1u);
    let y0 = min(u32(py0 * scale), dims.y - 1u);
    let y1 = min(u32(py1 * scale), dims.y - 1u);
    let z = max(max(textureLoad(hiz, vec2u(x0, y0), level).r, textureLoad(hiz, vec2u(x1, y0), level).r), max(textureLoad(hiz, vec2u(x0, y1), level).r, textureLoad(hiz, vec2u(x1, y1), level).r));
    return lo.z > z;
}
