// Frame step BloomDown (BloomPass, level LEVEL writes bloom.down.LEVEL at 1 / 2^(LEVEL + 1) resolution): 13-tap
// downsample (Jimenez 2014, CoD: Advanced Warfare). Level 0 reads the taa output (hdr.taa) and prefilters every tap first:
// emissive pixels (material bit 15) x bloom.emissive_gain (bloom input only), then the soft threshold with a quadratic
// knee (Unity / UE): w = max(min(max(b - t + k, 0), 2k)² / 4k, b - t) / b with b = brightest channel; its five 2x2 boxes
// are Karis-averaged (weight 1 / (1 + luma)) against fireflies. Higher levels read the previous level.
// With bloom.scatter > 0 the filters are those of Unity URP: level 0 averages 13 taps half as far apart and applies the
// threshold to the average (thin bright lines glow less than areas), higher levels are a 9 x 5 gaussian.
// The pass prepends LEVEL, FIRST, the group 1 declarations (source, linear_sampler, gbuffer_material on level 0) and
// is_emissive_pixel (false above level 0); common.wgsl and scene_common.wgsl come first.

// Soft threshold with a quadratic knee on the brightest channel.
fn threshold(c: vec3f) -> vec3f {
    let brightness = max(c.r, max(c.g, c.b));
    let knee = fog.bloom_knee;
    var soft = clamp(brightness - fog.bloom_threshold + knee, 0.0, 2.0 * knee);
    soft = soft * soft / (4.0 * knee + 1e-5);
    let w = max(soft, brightness - fog.bloom_threshold) / max(brightness, 1e-5);
    return c * w;
}

// Level 0 source pixel: emissive gain per pixel (so the halo stays symmetric across emissive edges), clamped >= 0.
fn source_pixel(pixel: vec2i, size: vec2i) -> vec3f {
    let q = clamp(pixel, vec2i(0), size - 1);
    var c = max(textureLoad(source, q, 0).rgb, vec3f(0.0));
    if (is_emissive_pixel(q)) {
        c = c * fog.bloom_emissive_gain;
    }
    return c;
}

fn source_at(uv: vec2f, offset: vec2f, texel: vec2f) -> vec3f {
    let p = uv + offset * texel;
    if (!FIRST) {
        return textureSampleLevel(source, linear_sampler, p, 0.0).rgb;
    }
    // Bilinear by hand over the 4 source pixels around p, gain applied per pixel.
    let size = vec2i(textureDimensions(source));
    let h = p * vec2f(size) - 0.5;
    let base = vec2i(floor(h));
    let f = h - floor(h);
    let top = mix(source_pixel(base, size), source_pixel(base + vec2i(1, 0), size), f.x);
    let bottom = mix(source_pixel(base + vec2i(0, 1), size), source_pixel(base + vec2i(1, 1), size), f.x);
    return mix(top, bottom, f.y);
}

fn tap(uv: vec2f, offset: vec2f, texel: vec2f) -> vec3f {
    let c = source_at(uv, offset, texel);
    if (!FIRST) {
        return c;
    }
    return threshold(c);
}

fn scatter_prefilter(uv: vec2f, texel: vec2f) -> vec3f {
    var sum = vec3f(0.0);
    for (var y = -1; y <= 1; y++) {
        for (var x = -1; x <= 1; x++) {
            // Overlapping 2 x 2 boxes: 1 for a corner, 2 for an edge, 4 for the center, each x 0.125 / 4.
            let weight = f32((2 - abs(x)) * (2 - abs(y))) * 0.03125;
            sum += weight * source_at(uv, vec2f(f32(x), f32(y)), texel);
        }
    }
    for (var i = 0; i < 4; i++) {
        sum += 0.125 * source_at(uv, vec2f(f32(i & 1) - 0.5, f32(i >> 1u) - 0.5), texel);
    }
    return threshold(min(sum, vec3f(65472.0)));
}

fn scatter_blur(uv: vec2f, texel: vec2f) -> vec3f {
    var across = array<f32, 5>(0.22702703, 0.19459459, 0.12162162, 0.05405405, 0.01621622);
    var down_offsets = array<f32, 5>(-6.46153846, -2.76923076, 0.0, 2.76923076, 6.46153846);
    var down = array<f32, 5>(0.07027027, 0.31621622, 0.22702703, 0.31621622, 0.07027027);
    var sum = vec3f(0.0);
    for (var y = 0; y < 5; y++) {
        for (var x = -4; x <= 4; x++) {
            sum += down[y] * across[abs(x)] * source_at(uv, vec2f(2.0 * f32(x), down_offsets[y]), texel);
        }
    }
    return sum;
}

fn karis(sum4: vec3f) -> vec4f {
    let avg = sum4 * 0.25;
    let w = 1.0 / (1.0 + luminance(avg));
    return vec4f(avg * w, w);
}

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
    let divisor = 2u << LEVEL;
    let out_size = (vec2u(frame.viewport) + vec2u(divisor - 1u)) / divisor;
    let uv = frag.xy / vec2f(out_size);
    let texel = 1.0 / vec2f(textureDimensions(source));
    if (fog.bloom_scatter > 0.0) {
        if (FIRST) {
            return vec4f(scatter_prefilter(uv, texel), 1.0);
        }
        return vec4f(scatter_blur(uv, texel), 1.0);
    }
    let a = tap(uv, vec2f(-2.0, -2.0), texel);
    let b = tap(uv, vec2f(0.0, -2.0), texel);
    let c = tap(uv, vec2f(2.0, -2.0), texel);
    let d = tap(uv, vec2f(-2.0, 0.0), texel);
    let e = tap(uv, vec2f(0.0, 0.0), texel);
    let f = tap(uv, vec2f(2.0, 0.0), texel);
    let g = tap(uv, vec2f(-2.0, 2.0), texel);
    let h = tap(uv, vec2f(0.0, 2.0), texel);
    let i = tap(uv, vec2f(2.0, 2.0), texel);
    let j = tap(uv, vec2f(-1.0, -1.0), texel);
    let k = tap(uv, vec2f(1.0, -1.0), texel);
    let l = tap(uv, vec2f(-1.0, 1.0), texel);
    let m = tap(uv, vec2f(1.0, 1.0), texel);
    if (!FIRST) {
        let result = e * 0.125 + (a + c + g + i) * 0.03125 + (b + d + f + h) * 0.0625 + (j + k + l + m) * 0.125;
        return vec4f(result, 1.0);
    }
    let center = karis(j + k + l + m) * 0.5;
    let tl = karis(a + b + d + e) * 0.125;
    let tr = karis(b + c + e + f) * 0.125;
    let bl = karis(d + e + g + h) * 0.125;
    let br = karis(e + f + h + i) * 0.125;
    let sum = center + tl + tr + bl + br;
    return vec4f(sum.rgb / max(sum.a, 1e-6), 1.0);
}
