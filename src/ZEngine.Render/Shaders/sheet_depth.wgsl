// fs_depth of the grass sheet (see sheet_screen.wgsl).

@group(0) @binding(0) var depth: texture_depth_multisampled_2d;

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @builtin(frag_depth) f32 {
    let c = vec2i(frag.xy);
    var nearest = 1.0;
    for (var i = 0; i < i32(textureNumSamples(depth)); i++) {
        nearest = min(nearest, textureLoad(depth, c, i));
    }
    return nearest;
}
