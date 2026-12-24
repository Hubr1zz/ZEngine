// Depth pyramid for the GPU-driven occlusion test (S5). Level 0 = ceil(w / 2) x ceil(h / 2) of the frame depth, each
// level the max (farthest) depth of the 2x2 texels below it, clamped at odd edges, down to 1x1. CPU mirror:
// HizLevels.Build. hiz_first reads the depth attachment, hiz_down the previous level (separate bindings). The texture
// is padded so its floor-sized mips hold the ceil-sized levels; `level` gives the logical sizes.

@group(0) @binding(0) var src_depth: texture_depth_2d;
@group(0) @binding(1) var src_level: texture_2d<f32>;
@group(0) @binding(2) var dst: texture_storage_2d<r32float, write>;

struct HizLevel {
    src_size: vec2u,
    dst_size: vec2u,
}

@group(0) @binding(3) var<uniform> level: HizLevel;

@compute @workgroup_size(8, 8)
fn hiz_first(@builtin(global_invocation_id) id: vec3u) {
    if (id.x >= level.dst_size.x || id.y >= level.dst_size.y) {
        return;
    }
    let src = level.src_size;
    let p0 = id.xy * 2u;
    let p1 = min(p0 + 1u, src - 1u);
    let z = max(max(textureLoad(src_depth, p0, 0), textureLoad(src_depth, vec2u(p1.x, p0.y), 0)), max(textureLoad(src_depth, vec2u(p0.x, p1.y), 0), textureLoad(src_depth, p1, 0)));
    textureStore(dst, id.xy, vec4f(z, 0.0, 0.0, 0.0));
}

@compute @workgroup_size(8, 8)
fn hiz_down(@builtin(global_invocation_id) id: vec3u) {
    if (id.x >= level.dst_size.x || id.y >= level.dst_size.y) {
        return;
    }
    let src = level.src_size;
    let p0 = id.xy * 2u;
    let p1 = min(p0 + 1u, src - 1u);
    let z = max(max(textureLoad(src_level, p0, 0).r, textureLoad(src_level, vec2u(p1.x, p0.y), 0).r), max(textureLoad(src_level, vec2u(p0.x, p1.y), 0).r, textureLoad(src_level, p1, 0).r));
    textureStore(dst, id.xy, vec4f(z, 0.0, 0.0, 0.0));
}
