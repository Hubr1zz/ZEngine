// Thin lines where the depth jumps (outline.*, on by default), part of FogApply: drawn on the surface before the fog,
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
    building: OutlineStyle,       // everything else
    foliage: OutlineStyle,        // materials with OUTLINE_FOLIAGE_FLAG
    decor: OutlineStyle,          // materials with OUTLINE_DECOR_FLAG
}

// 1 / view depth of a depth value; linear over the screen on every plane.
fn inverse_depth(z: f32) -> f32 {
    return (frame.inv_view_proj * vec4f(0.0, 0.0, z, 1.0)).w;
}

fn inverse_depth_at(coord: vec2i) -> f32 {
    return inverse_depth(textureLoad(depth, clamp(coord, vec2i(0), vec2i(frame.viewport) - 1), 0));
}

// Line at coord (inverse depth w) from the jump along one screen axis, 0..1. The second difference of 1 / depth is 0 on a
// plane at any angle; it is taken on the near side of a jump only, so the line is one pixel wide and lies on the object in
// front. Parts less than 4 pixels wide get a fainter line, 1 pixel none: both their edges are lines, which would cover them
// and turn a far white railing black.
fn outline_along(coord: vec2i, w: f32, axis: vec2i, style: OutlineStyle) -> f32 {
    let a = inverse_depth_at(coord - axis);
    let b = inverse_depth_at(coord + axis);
    let jump = 2.0 * w - a - b;
    let line = smoothstep(style.threshold, style.threshold_full, jump / w);
    if (line <= 0.0) {
        return 0.0;
    }
    // Inwards from the jump until the surface ends as well: a drop that is a good part of the jump.
    let inwards = select(-axis, axis, a < b);
    let slope = max(a, b) - w;
    if (-slope > 0.25 * jump) {
        return 0.0;
    }
    for (var i = 2; i < 4; i++) {
        if (w + slope * f32(i) - inverse_depth_at(coord + inwards * i) > 0.25 * jump) {
            return line * f32(i - 1) / 3.0;
        }
    }
    return line;
}

// The surface color c with its line: pixel coord with depth z, dist m from the camera; the style is that of the object in front.
fn outlined(c: vec3f, coord: vec2i, z: f32, dist: f32, style: OutlineStyle) -> vec3f {
    if (style.strength <= 0.0 || dist >= style.fade_far) {
        return c;
    }
    let w = inverse_depth(z);
    let line = max(outline_along(coord, w, vec2i(1, 0), style), outline_along(coord, w, vec2i(0, 1), style));
    let fade = pow(1.0 - smoothstep(style.fade_near, style.fade_far, dist), style.fade_curve);
    let lightness = pow(saturate(luminance(c)), 1.0 / 3.0);
    return mix(c, mix(style.color_min, style.color_max, lightness), style.strength * fade * line);
}
