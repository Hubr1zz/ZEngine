// Grass sheet: reading the field textures, and the part of the shading that only depends on where a blade stands
// (root_shading): evaluated once per blade by sheet_generate.wgsl and per pixel by the floor. After sheet_common.wgsl
// and the declarations of sheet, field_tex (rgba32float), land_tex, mask_tex, tuft_tex and field_sampler.

fn load_field(coord: vec2i) -> vec4f {
    return textureLoad(field_tex, clamp(coord, vec2i(0), vec2i(i32(sheet.resolution) - 1)), 0);
}

// x sheet height, y lean, z thickness toward the sun (m), w tone offset. Bilinear by hand (rgba32float).
fn sample_field(xz: vec2f) -> vec4f {
    let h = (xz - sheet.field.xy) / sheet.field.w - 0.5;
    let base = vec2i(floor(h));
    let f = h - floor(h);
    let top = mix(load_field(base), load_field(base + vec2i(1, 0)), f.x);
    let bottom = mix(load_field(base + vec2i(0, 1)), load_field(base + vec2i(1, 1)), f.x);
    return mix(top, bottom, f.y);
}

fn field_uv(xz: vec2f) -> vec2f {
    return (xz - sheet.field.xy) * sheet.field.z;
}

fn sample_land(xz: vec2f) -> vec4f {
    return textureSampleLevel(land_tex, field_sampler, field_uv(xz), 0.0);
}

fn sample_mask(xz: vec2f) -> vec4f {
    return textureSampleLevel(mask_tex, field_sampler, field_uv(xz), 0.0);
}

fn field_coord(xz: vec2f) -> vec2i {
    return clamp(vec2i(floor((xz - sheet.field.xy) / sheet.field.w)), vec2i(0), vec2i(i32(sheet.resolution) - 1));
}

// The sheet's own waves and the terrain, each with its own strength.
fn sheet_normal(xz: vec2f, terrain_slope: vec2f) -> vec3f {
    let e = sheet.field.w * 2.0;
    let dx = sample_field(xz + vec2f(e, 0.0)).x - sample_field(xz - vec2f(e, 0.0)).x;
    let dz = sample_field(xz + vec2f(0.0, e)).x - sample_field(xz - vec2f(0.0, e)).x;
    let slope = (vec2f(dx, dz) / (2.0 * e) - terrain_slope) * sheet.p.highlight_normal_strength + terrain_slope * sheet.p.terrain_contrast;
    return normalize(vec3f(-slope.x, 1.0, -slope.y));
}

struct RootShade {
    tone: f32,         // place on the color ramp
    shadow: f32,       // sun left after clouds; reach_sun takes the relief shadow off
    back: f32,         // side facing away from the sun
    lit: f32,          // slope facing the sun
    interior: f32,     // 1 inside a lit area, 0 at its edge
    patch_level: f32,
    path: f32,         // thickness of grass toward the sun (m)
    canopy_y: f32,     // world height of the sheet
    relief: f32,       // depth in relief shadow at the height of the sheet (relief_shade)
}

fn root_shading(xz: vec2f, random: f32) -> RootShade {
    let field = sample_field(xz);
    let land = sample_land(xz);
    let mask = sample_mask(xz);
    let tuft_random = textureLoad(tuft_tex, field_coord(xz), 0).z;
    let raised = step(fract(tuft_random * 23.71 + 0.53), sheet.p.tuft_coverage);
    let n = sheet_normal(xz, land.yz);
    var shade: RootShade;
    shade.shadow = 1.0 - mask.x * sheet.p.cloud_strength;
    shade.relief = land.w;
    shade.back = back_shade(n);
    shade.lit = smoothstep(sheet.p.highlight_threshold, sheet.p.highlight_threshold + sheet.p.highlight_softness, dot(n, sheet.to_light) - sheet.to_light.y);
    shade.tone = base_tone(xz, mask.z) + field.w + (tuft_random - 0.5) * sheet.p.tuft_tone_variation + raised * sheet.p.tuft_raised_tone + (random - 0.5) * sheet.p.blade_tone_variation;
    shade.interior = (1.0 - mask.y * sheet.p.cloud_strength) * sheet_saturate(1.0 - shade.lit);
    shade.patch_level = mask.z;
    shade.path = field.z;
    shade.canopy_y = sheet.ground_y + field.x;
    return shade;
}

// Takes the relief shadow off for a point this many meters above the sheet. A tip that reaches out of it is in the sun
// whatever way the slope below faces.
fn reach_sun(root: RootShade, above: f32) -> RootShade {
    let softness = RELIEF_SOFTNESS * max(max(sheet.p.terrain_height, sheet.p.canopy_height), 0.01);
    let remaining = relief_shade(root.relief - above / softness);
    let reached = relief_shade(root.relief) - remaining;
    var result = root;
    result.shadow *= 1.0 - remaining * sheet.p.relief_shadow;
    result.back *= 1.0 - reached;
    result.lit = max(result.lit, reached);
    return result;
}

// Appears where the slope faces further away from the sun than flat ground does.
fn back_shade(n: vec3f) -> f32 {
    return sheet.p.back_shade * smoothstep(0.02, 0.3, sheet.to_light.y - dot(n, sheet.to_light));
}

fn base_tone(xz: vec2f, patch_level: f32) -> f32 {
    return sheet.p.base_tone + (patch_level - 0.5) * 2.0 * sheet.p.patch_strength + (tone_fbm(xz * sheet.p.noise_scale) - 0.5) * 2.0 * sheet.p.noise_strength;
}
