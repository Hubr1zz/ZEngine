// Painted highlight of rough metal: shading = lit materials with brush_light > 0 (.materials), called from lighting.wgsl.
// A rough surface has no mirror image of the light, only a wide band where it is turned halfway between light and viewer. The
// alpha of the base color texture is the brush relief, spread evenly over 0..1. It breaks the band up: a wide cool sheen, a
// half tone with a dry brush edge inside it, and a grainy core. The relief shifts where each layer starts, so the tones run
// into each other along the strokes instead of fading evenly. An opaque texture (alpha 1) gets the band without strokes.
// The strokes run across the first texture coordinate (around a cylinder), and scratched metal spreads the light across its
// scratches: the highlight is stretched along that coordinate into a band over the whole width of a drum or pipe.
// Prepended after specular.wgsl by LightingPass; with brush_light = 0 nothing here runs and gbuffer.albedo.a stays 1.

const BRUSH_SHEEN_POWER: f32 = 5.0;
const BRUSH_SHEEN_GAIN: f32 = 0.11;
const BRUSH_TONE_POWER: f32 = 22.0;
const BRUSH_TONE_GAIN: f32 = 0.075;
const BRUSH_CORE_POWER: f32 = 170.0;
const BRUSH_CORE_GAIN: f32 = 0.32;
const BRUSH_COOL: vec3f = vec3f(0.93, 1.0, 1.08);
const BRUSH_STRETCH: f32 = 0.85;       // 0 = round highlight, 1 = no falloff along the band
const BRUSH_LOBE_SIDE: f32 = 0.35;     // how far the probes' brightest side pulls the indirect light away from straight above

// Direction of the indirect light for the highlight: from above, leaning toward the brightest side of the probes. Bounce light
// alone has no clear side, or one turned away from the viewer, and round shapes in the shade would look flat.
fn brush_indirect(lobe: vec3f) -> vec3f {
    return vec3f(lobe.x * BRUSH_LOBE_SIDE, 1.0, lobe.z * BRUSH_LOBE_SIDE);
}

// How close n is to halfway between light and viewer, 0..1. toward = sum of the directions to the lights x their luminance,
// amount = sum of the luminances; opposite lights cancel out. view_dir from the camera to the point.
fn brush_band(n: vec3f, axis: vec3f, view_dir: vec3f, toward: vec3f, amount: f32) -> f32 {
    let directed = length(toward);
    if (directed < 1e-5) {
        return 0.0;
    }
    let l = toward / directed;
    let middle = l - view_dir;
    let half_way = middle - axis * (dot(middle, axis) * BRUSH_STRETCH);
    let lit = smoothstep(-0.2, 0.35, dot(n, l)) * saturate(3.0 * directed / max(amount, 1e-5));
    return saturate(dot(n, half_way) / max(length(half_way), 1e-4)) * lit;
}

// Added to the finished lit color (linear). light = the light arriving at the pixel, as in lit_color.
fn brush_color(relief: f32, band: f32, albedo: vec3f, light: vec3f, strength: f32) -> vec3f {
    let offset = relief - 0.5;
    let sheen = pow(band, BRUSH_SHEEN_POWER) * (1.0 + 0.7 * offset);
    let half_tone = pow(band, BRUSH_TONE_POWER);
    let tone = smoothstep(0.0, 1.05, half_tone + offset * 0.55) * smoothstep(0.0, 0.3, half_tone);
    let middle = pow(band, BRUSH_CORE_POWER);
    let core = smoothstep(0.40, 1.30, middle + offset * 1.0) * smoothstep(0.0, 0.35, middle);
    let exposed = vec3f(1.0) - exp(-light * frame.light_scale);
    let cool = BRUSH_COOL * mix(luminance(albedo) * 2.0 + 0.6, 1.0, 0.5);
    return exposed * (cool * (sheen * BRUSH_SHEEN_GAIN + tone * BRUSH_TONE_GAIN) + vec3f(core * BRUSH_CORE_GAIN)) * strength;
}
