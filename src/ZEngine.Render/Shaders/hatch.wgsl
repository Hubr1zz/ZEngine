// Pen strokes on materials with hatch = 1 (预研规划 第 5 节 "排线"): small groups of short parallel lines with blank areas between.
// hatch_bake.wgsl draws the groups into a tile once, geometry.wgsl calls hatch_pattern (hatch_pattern.wgsl) for the line that
// lies on a pixel, lighting.wgsl asks how dark it is in the middle of that line's group and draws the whole group or nothing.
// The light only ever picks lines, it never places them. Long groups (hatch.long_share) are the exception to the whole: they
// lie side by side over the whole surface, and every pixel decides for itself, so that the lines end where the shade does
// (hatch.light_cut). They carry the shading, the short groups across them the darkest places.
// The pattern lies in texture space, the lines along v (up on walls, lengthwise on beams and roots), so they follow the
// surface and move with it. A mesh without texture coordinates gets none.
// The high bytes of gbuffer.material rgb hold one record per pixel: coverage (5 bits, 0 = no line), the density from which
// it is drawn (6 bits), whether its group is a long one (1 bit) and the middle of the group on screen (2 x 6 bits, HATCH_GRID).

struct Hatch {
    spacing_px: f32,
    width_px: f32,
    strength: f32,                // 0 = off
    base_spacing: f32,
    fade_near: f32,
    fade_far: f32,
    fade_curve: f32,
    far_width: f32,
    far_spacing: f32,
    tone_dark: f32,
    tone_light: f32,
    grain: f32,                   // density in full light
    crease: f32,
    blank: f32,                   // hatch.patch
    lines_min: f32,
    lines_max: f32,
    stroke_length: f32,
    length_random: f32,
    spacing_random: f32,
    group_density: f32,
    scatter: f32,                 // radians a group may turn away from the surface direction
    bend: f32,
    cross: f32,
    cross_turn: f32,              // radians between the two layers, to either side
    cross_share: f32,
    graze_start: f32,             // cosines between the surface normal and the view
    graze_end: f32,
    cross_cos2: f32,              // squared cosine of cross_turn
    long_share: f32,
    long_length: f32,
    light_cut: f32,
    form: f32,
    reach: f32,                   // m
    stain: f32,
    pale_start: f32,              // OKLab lightness
    pale_end: f32,
    pale_lines: f32,
    pale_ink: f32,
    cross_length: f32,            // of the length and the width of the other lines
    cross_width: f32,
    break_width: f32,             // px
    _pad0: f32,
    _pad1: f32,
    _pad2: f32,
}

const HATCH_TILE_LINES: f32 = 128.0;   // line distances per side of the tile (HatchResources.TileLines)
const HATCH_NEAREST: f32 = 0.15;       // stored distance of a full line's middle
const HATCH_GRID: i32 = 4;             // pixels between the places a group's middle is rounded to, the same for all its pixels

// How near counts, 1 = up to hatch.fade_near, 0 = from hatch.fade_far on.
fn hatch_nearness(dist: f32) -> f32 {
    return pow(1.0 - saturate((dist - hatch.fade_near) / (hatch.fade_far - hatch.fade_near)), hatch.fade_curve);
}

// How many of the lines a place gets, 0..1: the shade, less on sides turned to the light (away = 0 toward it, 1 away from it;
// it tells the sides of a body apart where all of them lie in shadow), and more in nooks and under edges and on stains.
fn hatch_density(light_pos: f32, penumbra: f32, away: f32, nook: f32, stain: f32) -> f32 {
    let dark = 1.0 - smoothstep(hatch.tone_dark, hatch.tone_light, light_pos);
    let shade = max(dark, 0.8 * penumbra) * mix(1.0, away, hatch.form);
    return saturate(max(shade, hatch.grain) + hatch.crease * nook + hatch.stain * stain);
}

// How pale a surface is by the lightness of its color: pale ones get fewer lines (hatch.pale_lines) and fainter ones (hatch.pale_ink).
fn hatch_pale(lightness: f32) -> f32 {
    return smoothstep(hatch.pale_start, hatch.pale_end, lightness);
}

struct HatchMark {
    cover: f32,        // 0 = no line here
    needs: f32,        // density from which the group is drawn
    middle: vec2i,     // pixel in the middle of the group
    long: bool,
}

fn hatch_unpack(material: vec3u, coord: vec2i) -> HatchMark {
    let high = material >> vec3u(8u);
    let bits = high.x | (high.y << 8u) | (high.z << 16u);
    let away = vec2i(vec2u((bits >> 12u) & 63u, bits >> 18u)) - 32;
    return HatchMark(f32(bits & 31u) / 31.0, f32((bits >> 5u) & 63u) / 63.0, (coord / HATCH_GRID + away) * HATCH_GRID + HATCH_GRID / 2, (bits & 2048u) != 0u);
}

fn hatch_pack(cover: f32, needs: f32, long: bool, middle: vec2f, coord: vec2i) -> vec3u {
    let away = vec2u(clamp(vec2i(floor(middle)) / HATCH_GRID - coord / HATCH_GRID, vec2i(-32), vec2i(31)) + 32);
    let bits = u32(round(cover * 31.0)) | (u32(round(needs * 63.0)) << 5u) | select(0u, 2048u, long) | (away.x << 12u) | (away.y << 18u);
    return vec3u(bits & 0xFFu, (bits >> 8u) & 0xFFu, bits >> 16u) << vec3u(8u);
}

// Line coverage x opacity of a pixel, density = that of the pixel for a long group, that of the middle for a short one.
fn hatch_stroke(mark: HatchMark, density: f32, dist: f32) -> f32 {
    return mark.cover * smoothstep(0.0, 0.1, density * 1.1 - mark.needs) * hatch.strength * hatch_nearness(dist);
}
