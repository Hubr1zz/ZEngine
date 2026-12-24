// fs_fill of the grass sheet (see sheet_screen.wgsl).

@group(0) @binding(0) var picture: texture_2d<f32>;
@group(0) @binding(1) var depth: texture_depth_2d;

struct Filled {
    @location(0) color: vec4f,
    @builtin(frag_depth) depth: f32,
}

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> Filled {
    let c = vec2i(frag.xy);
    return Filled(textureLoad(picture, c, 0), textureLoad(depth, c, 0));
}
