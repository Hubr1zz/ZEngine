// Grass sheet, the full-screen steps of GrassSheetDrawPass around the draws, on the engine's side of the frame:
// fs_sky draws the sky where the deferred objects leave the background; with multisampling fs_fill copies picture and
// depth into the multisampled target first, and fs_depth writes the nearest sample's depth back, so water and particles
// are still hidden by the grass. Each step declares its own inputs; fs_sky takes the same vs_main from common.wgsl.

@vertex
fn vs_main(@builtin(vertex_index) index: u32) -> @builtin(position) vec4f {
    let uv = vec2f(f32((index << 1u) & 2u), f32(index & 2u));
    return vec4f(uv * 2.0 - 1.0, 0.0, 1.0);
}
