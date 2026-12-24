// Frame step Taa, resolve (TaaPass, full screen): blends the jittered linear HDR frame (fog-apply output) with the
// history, writing the new (unsharpened) history. Per pixel:
// 1. motion of the nearest-depth pixel in the 3x3 neighborhood (Karis 2014); background (depth 1) has no G-buffer
//    motion, so its motion comes from reprojecting the far-plane point with the unjittered previous view-projection;
// 2. history at uv - motion with a 5-tap Catmull-Rom (bilinear taps); outside the screen = current only;
// 3. variance clip (Salvi 2016): 3x3 mean μ and standard deviation σ of the current frame in YCoCg, box = μ ± taa.clip_gamma
//    σ; the history is clipped toward the box center along the line to it (not clamped per axis);
// 4. alpha = max(1 - taa.feedback, 1 / (n + 1)) with n valid history frames (n = 0: current only), weights scaled by
//    1 / (1 + luma) (Karis) against bright flicker;
// 5. reactive (D23): the current frame's alpha above 1 (particles add it, fog apply writes 1) pulls alpha toward 1, so
//    fast thin particles without motion vectors are not smeared into the history: alpha' = mix(alpha, 1, saturate(a - 1)).
// Emissive pixels and the sky take part like everything else. TaaMath.cs mirrors YCoCg, the clip and the alpha.
// common.wgsl (Frame) is prepended at load time.

struct Taa {
    feedback: f32,        // taa.feedback
    clip_gamma: f32,      // taa.clip_gamma
    sharpen: f32,         // taa.sharpen (sharpen pass)
    history_frames: f32,  // n: valid history frames, 0 = none
}

@group(0) @binding(0) var current: texture_2d<f32>;
@group(0) @binding(1) var depth: texture_depth_2d;
@group(0) @binding(2) var motion: texture_2d<f32>;
@group(0) @binding(3) var history: texture_2d<f32>;
@group(0) @binding(4) var linear_sampler: sampler;
@group(0) @binding(5) var<uniform> frame: Frame;
@group(0) @binding(6) var<uniform> taa: Taa;

@vertex
fn vs_main(@builtin(vertex_index) index: u32) -> @builtin(position) vec4f {
    let uv = vec2f(f32((index << 1u) & 2u), f32(index & 2u));
    return vec4f(uv * 2.0 - 1.0, 0.0, 1.0);
}

fn luma(c: vec3f) -> f32 {
    return dot(c, vec3f(0.2126, 0.7152, 0.0722));
}

fn rgb_to_ycocg(c: vec3f) -> vec3f {
    return vec3f(0.25 * c.r + 0.5 * c.g + 0.25 * c.b, 0.5 * c.r - 0.5 * c.b, -0.25 * c.r + 0.5 * c.g - 0.25 * c.b);
}

fn ycocg_to_rgb(c: vec3f) -> vec3f {
    let t = c.x - c.z;
    return vec3f(t + c.y, c.x + c.z, t - c.y);
}

// Moves h toward the box center until it lies inside the box (center ± extent); points inside stay.
fn clip_aabb(center: vec3f, extent: vec3f, h: vec3f) -> vec3f {
    let v = h - center;
    let units = abs(v) / max(extent, vec3f(1e-6));
    let m = max(units.x, max(units.y, units.z));
    if (m <= 1.0) {
        return h;
    }
    return center + v / m;
}

// 5-tap Catmull-Rom of the history (MJP's 9-tap bilinear form without the four corner taps), weights renormalized.
fn history_catmull_rom(uv: vec2f) -> vec3f {
    let size = vec2f(textureDimensions(history));
    let position = uv * size;
    let center = floor(position - 0.5) + 0.5;
    let f = position - center;
    let w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    let w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    let w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    let w3 = f * f * (-0.5 + 0.5 * f);
    let w12 = w1 + w2;
    let p0 = (center - 1.0) / size;
    let p3 = (center + 2.0) / size;
    let p12 = (center + w2 / w12) / size;
    var sum = textureSampleLevel(history, linear_sampler, vec2f(p12.x, p0.y), 0.0).rgb * (w12.x * w0.y);
    sum = sum + textureSampleLevel(history, linear_sampler, vec2f(p0.x, p12.y), 0.0).rgb * (w0.x * w12.y);
    sum = sum + textureSampleLevel(history, linear_sampler, p12, 0.0).rgb * (w12.x * w12.y);
    sum = sum + textureSampleLevel(history, linear_sampler, vec2f(p3.x, p12.y), 0.0).rgb * (w3.x * w12.y);
    sum = sum + textureSampleLevel(history, linear_sampler, vec2f(p12.x, p3.y), 0.0).rgb * (w12.x * w3.y);
    let weight = w12.x * w0.y + w0.x * w12.y + w12.x * w12.y + w3.x * w12.y + w12.x * w3.y;
    return max(sum / weight, vec3f(0.0));
}

// Camera-only motion of a background pixel: its far-plane point reprojected with the previous view-projection.
fn background_motion(frag: vec2f) -> vec2f {
    let pixel = frag - frame.jitter;
    let ndc = vec2f(pixel.x / frame.viewport.x * 2.0 - 1.0, 1.0 - pixel.y / frame.viewport.y * 2.0);
    let world_h = frame.inv_view_proj_nojitter * vec4f(ndc, 1.0, 1.0);
    let clip = frame.prev_view_proj * vec4f(world_h.xyz / world_h.w, 1.0);
    if (clip.w <= 1e-6) {
        return vec2f(4.0);
    }
    let prev = vec2f(clip.x / clip.w * 0.5 + 0.5, 0.5 - clip.y / clip.w * 0.5);
    return pixel / frame.viewport - prev;
}

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
    let size = vec2i(textureDimensions(current));
    let coord = vec2i(frag.xy);
    let current_texel = textureLoad(current, coord, 0);
    let c = max(current_texel.rgb, vec3f(0.0));
    if (taa.history_frames < 0.5) {
        return vec4f(c, 1.0);
    }
    var m1 = vec3f(0.0);
    var m2 = vec3f(0.0);
    var nearest = coord;
    var nearest_z = 2.0;
    for (var dy = -1; dy <= 1; dy = dy + 1) {
        for (var dx = -1; dx <= 1; dx = dx + 1) {
            let q = clamp(coord + vec2i(dx, dy), vec2i(0), size - 1);
            let y = rgb_to_ycocg(max(textureLoad(current, q, 0).rgb, vec3f(0.0)));
            m1 = m1 + y;
            m2 = m2 + y * y;
            let z = textureLoad(depth, q, 0);
            if (z < nearest_z) {
                nearest_z = z;
                nearest = q;
            }
        }
    }
    var mv = textureLoad(motion, nearest, 0).xy;
    if (nearest_z >= 1.0) {
        mv = background_motion(frag.xy);
    }
    let prev_uv = frag.xy / vec2f(size) - mv;
    if (any(prev_uv < vec2f(0.0)) || any(prev_uv > vec2f(1.0))) {
        return vec4f(c, 1.0);
    }
    let mean = m1 / 9.0;
    let sigma = sqrt(max(m2 / 9.0 - mean * mean, vec3f(0.0)));
    let h = ycocg_to_rgb(clip_aabb(mean, sigma * taa.clip_gamma, rgb_to_ycocg(history_catmull_rom(prev_uv))));
    let alpha = mix(max(1.0 - taa.feedback, 1.0 / (taa.history_frames + 1.0)), 1.0, saturate(current_texel.a - 1.0));
    let wc = alpha / (1.0 + luma(c));
    let wh = (1.0 - alpha) / (1.0 + luma(max(h, vec3f(0.0))));
    return vec4f(max((c * wc + h * wh) / (wc + wh), vec3f(0.0)), 1.0);
}
