// Present pass: c = scene + bloom x bloom.intensity (bloom.up.0 upsampled with a 3x3 tent), x the vignette factor
// (frame.post: strength after the post zones, inner, outer; 1 - strength x smoothstep(inner, outer, d), d = distance
// from the center with the corner at 1), then the tone map of
// present.tonemap per channel: 0 = clamp, 1 = Reinhard c / (1 + c), 2 = shoulder: identity below s = present.shoulder,
// s + (1 - s)(1 - exp(-(c - s) / (1 - s))) above, so palette colors below the shoulder keep their value while bright
// fog and bloom roll off smoothly toward 1. Then sRGB encode into the (non-sRGB) final target, plus the output dither
// (frame.post.w 8-bit steps of static interleaved gradient noise). debug.view = vignette shows the factor as grey.
// Mirrored on the CPU by ColorMath.cs. common.wgsl (Frame, tent9) is prepended at load time.

@group(0) @binding(0) var hdr: texture_2d<f32>;
@group(0) @binding(1) var bloom: texture_2d<f32>;
@group(0) @binding(2) var linear_sampler: sampler;
@group(0) @binding(3) var<uniform> frame: Frame;

@vertex
fn vs_main(@builtin(vertex_index) index: u32) -> @builtin(position) vec4f {
    let uv = vec2f(f32((index << 1u) & 2u), f32(index & 2u));
    return vec4f(uv * 2.0 - 1.0, 0.0, 1.0);
}

fn srgb_encode(c: vec3f) -> vec3f {
    let x = clamp(c, vec3f(0.0), vec3f(1.0));
    let lo = x * 12.92;
    let hi = 1.055 * pow(x, vec3f(1.0 / 2.4)) - 0.055;
    return select(hi, lo, x <= vec3f(0.0031308));
}

fn shoulder(c: vec3f, s: f32) -> vec3f {
    let k = max(1.0 - s, 1e-4);
    let above = vec3f(s) + k * (vec3f(1.0) - exp(-(c - vec3f(s)) / k));
    return select(c, above, c > vec3f(s));
}

fn vignette(frag: vec2f) -> f32 {
    let p = frag * 2.0 - frame.viewport;
    let d = length(p) / length(frame.viewport);
    return 1.0 - frame.post.x * smoothstep(frame.post.y, frame.post.z, d);
}

fn ign(frag: vec2f) -> f32 {
    return fract(52.9829189 * fract(0.06711056 * frag.x + 0.00583715 * frag.y));
}

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
    var c = textureLoad(hdr, vec2i(frag.xy), 0).rgb;
    if (frame.bloom_intensity > 0.0) {
        c = c + tent9(bloom, linear_sampler, frag.xy / frame.viewport) * frame.bloom_intensity;
    }
    let v = vignette(frag.xy);
    if (frame.post_debug == 1u) {
        return vec4f(vec3f(v), 1.0);
    }
    c = max(c, vec3f(0.0)) * v;
    if (frame.tonemap == 1u) {
        c = c / (vec3f(1.0) + c);
    } else if (frame.tonemap == 2u) {
        c = shoulder(c, frame.shoulder);
    }
    return vec4f(srgb_encode(c) + vec3f((ign(frag.xy) - 0.5) * frame.post.w / 255.0), 1.0);
}
