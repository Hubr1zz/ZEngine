// Frame step BloomUp (BloomPass, level LEVEL writes bloom.up.LEVEL at the size of bloom.down.LEVEL): this level's
// downsample plus the next smaller level's result upsampled with a 3x3 tent (when that level is active, LEVEL + 1 <
// bloom.mips); the smallest active level is just its downsample. With bloom.scatter > 0 the two are mixed instead of
// added (Unity URP): the halo keeps its energy and scatter sets how wide it is. Level 0 applies bloom.tint. The pass prepends LEVEL, HAS_NEXT and the group 1
// declarations (current, next when HAS_NEXT, linear_sampler); common.wgsl and scene_common.wgsl come first.

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
    var c = textureLoad(current, vec2i(frag.xy), 0).rgb;
    if (HAS_NEXT && LEVEL + 1u < fog.bloom_mips) {
        let uv = frag.xy / vec2f(textureDimensions(current));
        let wide = tent_upsample(uv);
        if (fog.bloom_scatter > 0.0) {
            c = mix(c, wide, fog.bloom_scatter);
        } else {
            c = c + wide;
        }
    }
    if (LEVEL == 0u) {
        c *= fog.bloom_tint;
    }
    return vec4f(c, 1.0);
}
