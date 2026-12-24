// Frame step Taa, sharpen (TaaPass, full screen): writes hdr.taa (read by bloom and present) from the resolved history
// with a light CAS-style sharpen (AMD FidelityFX CAS idea): per channel, on c / (1 + c) so HDR values fit [0, 1), the
// 4-neighbor cross gets the negative weight -amp × taa.sharpen / 5 with amp = sqrt(min(min, 1 - max) / max) of the
// cross (less sharpening where the neighborhood is already contrasty), then mapped back. taa.sharpen = 0 is an exact copy
// (also used as the pass-through when TAA is off or a debug view is shown: source = fog-apply output).
// common.wgsl is prepended at load time.

struct Taa {
    feedback: f32,
    clip_gamma: f32,
    sharpen: f32,         // taa.sharpen, 0 = copy
    history_frames: f32,
}

@group(0) @binding(0) var source: texture_2d<f32>;
@group(0) @binding(1) var<uniform> taa: Taa;

@vertex
fn vs_main(@builtin(vertex_index) index: u32) -> @builtin(position) vec4f {
    let uv = vec2f(f32((index << 1u) & 2u), f32(index & 2u));
    return vec4f(uv * 2.0 - 1.0, 0.0, 1.0);
}

// HDR -> [0, 1) and back (Reinhard per channel).
fn compress(c: vec3f) -> vec3f {
    let x = max(c, vec3f(0.0));
    return x / (vec3f(1.0) + x);
}

fn expand(c: vec3f) -> vec3f {
    let x = clamp(c, vec3f(0.0), vec3f(0.999));
    return x / (vec3f(1.0) - x);
}

fn tap(coord: vec2i, size: vec2i) -> vec3f {
    return compress(textureLoad(source, clamp(coord, vec2i(0), size - 1), 0).rgb);
}

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
    let coord = vec2i(frag.xy);
    let center = textureLoad(source, coord, 0);
    if (taa.sharpen <= 0.0) {
        return center;
    }
    let size = vec2i(textureDimensions(source));
    let c = compress(center.rgb);
    let n = tap(coord + vec2i(0, -1), size);
    let s = tap(coord + vec2i(0, 1), size);
    let w = tap(coord + vec2i(-1, 0), size);
    let e = tap(coord + vec2i(1, 0), size);
    let lo = min(c, min(min(n, s), min(w, e)));
    let hi = max(c, max(max(n, s), max(w, e)));
    let amp = sqrt(clamp(min(lo, vec3f(1.0) - hi) / max(hi, vec3f(1e-5)), vec3f(0.0), vec3f(1.0)));
    let k = -amp * (taa.sharpen * 0.2);
    let sharpened = (c + k * (n + s + w + e)) / (vec3f(1.0) + 4.0 * k);
    return vec4f(expand(sharpened), 1.0);
}
