// Thin lines where the depth jumps (outline.*, off by default), part of FogApply: drawn on the surface before the fog,
// so far lines sink into it, and before TAA, which smooths them. Needs the depth texture of the pass.

struct OutlineStyle {
    color_min: vec3f,             // linear: the line on a black surface
    strength: f32,                // opacity, 0 = off
    color_max: vec3f,             // linear: the line on a white surface
    threshold: f32,               // relative depth jump where a line starts
    threshold_full: f32,          // and where it is full
    fade_near: f32,               // m
    fade_far: f32,
    fade_curve: f32,              // exponent of the fade
}

struct Outline {
    building: OutlineStyle,       // everything that is not foliage
    foliage: OutlineStyle,        // materials with FOLIAGE_FLAG
}

// 1 / view depth of a depth value; linear over the screen on every plane.
fn inverse_depth(z: f32) -> f32 {
    return (frame.inv_view_proj * vec4f(0.0, 0.0, z, 1.0)).w;
}

// The surface color c with its line: pixel coord with depth z, dist m from the camera. The second difference of 1 / depth
// is 0 on a plane at any angle; it is taken on the near side of a jump only, so the line is one pixel wide and lies on the
// object in front, whose style it takes.
fn outlined(c: vec3f, coord: vec2i, z: f32, dist: f32, style: OutlineStyle) -> vec3f {
    if (style.strength <= 0.0 || dist >= style.fade_far) {
        return c;
    }
    let limit = vec2i(frame.viewport) - 1;
    let w = inverse_depth(z);
    let x0 = inverse_depth(textureLoad(depth, max(coord - vec2i(1, 0), vec2i(0)), 0));
    let x1 = inverse_depth(textureLoad(depth, min(coord + vec2i(1, 0), limit), 0));
    let y0 = inverse_depth(textureLoad(depth, max(coord - vec2i(0, 1), vec2i(0)), 0));
    let y1 = inverse_depth(textureLoad(depth, min(coord + vec2i(0, 1), limit), 0));
    let jump = max(2.0 * w - x0 - x1, 2.0 * w - y0 - y1) / w;
    let fade = pow(1.0 - smoothstep(style.fade_near, style.fade_far, dist), style.fade_curve);
    let amount = style.strength * fade * smoothstep(style.threshold, style.threshold_full, jump);
    let lightness = pow(saturate(luminance(c)), 1.0 / 3.0);
    return mix(c, mix(style.color_min, style.color_max, lightness), amount);
}

