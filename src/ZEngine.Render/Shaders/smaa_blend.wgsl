// SMAA pass 3: mixes each pixel with the neighbor across its strongest edge. smaa_common.wgsl is prepended.

@group(0) @binding(0) var picture: texture_2d<f32>;
@group(0) @binding(1) var weights_tex: texture_2d<f32>;
@group(0) @binding(2) var linear_sampler: sampler;

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
    let c = vec2i(frag.xy);
    let last = vec2i(textureDimensions(picture)) - 1;
    let own = textureLoad(weights_tex, c, 0);
    let right = textureLoad(weights_tex, min(c + vec2i(1, 0), last), 0).a;
    let bottom = textureLoad(weights_tex, min(c + vec2i(0, 1), last), 0).g;
    let a = vec4f(right, bottom, own.z, own.x);
    if (a.x + a.y + a.z + a.w < 1e-5) {
        return textureLoad(picture, c, 0);
    }
    var offset = vec4f(0.0, a.y, 0.0, a.w);
    var weight = a.yw;
    if (max(a.x, a.z) > max(a.y, a.w)) {
        offset = vec4f(a.x, 0.0, a.z, 0.0);
        weight = a.xz;
    }
    weight /= weight.x + weight.y;
    let texel = 1.0 / vec2f(textureDimensions(picture));
    let uv = offset * vec4f(texel, -texel) + (frag.xy * texel).xyxy;
    return weight.x * textureSampleLevel(picture, linear_sampler, uv.xy, 0.0) + weight.y * textureSampleLevel(picture, linear_sampler, uv.zw, 0.0);
}
