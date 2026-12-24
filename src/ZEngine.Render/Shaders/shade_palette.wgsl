// 调色板查表 shared by the lighting pass (deferred) and forward objects (D32, D35), after common.wgsl and
// scene_common.wgsl (which has the lookup itself: sample_palette, palette_row, ramp, palette_hue): 受光位置 from a light
// amount and the D21 / D35 steps between the palette color and the surface color. ramp() reads pixel_noise, so a
// fragment shader sets pixel_noise = frame_ign(frag.xy) first. ShadingMath.cs mirrors row_light_ratio, base_color +
// apply_texture_detail and lit_color.

// 受光位置 of a light amount: 1 - exp(-L x palette.light_scale), before the texture-luma shift and the row's ramp.
fn light_position(amount: f32) -> f32 {
    return 1.0 - exp(-amount * frame.light_scale);
}

// Forward objects: display color (linear sRGB) of a palette row for a light amount, the lighting pass's path for a
// surface without texture, secondary rows or edge: 受光位置 -> ramp -> lookup -> saturation clip.
fn palette_color(row: u32, light_amount: f32) -> vec3f {
    return oklab_gamut_clip(sample_palette(row, ramp(row, light_position(light_amount))));
}

// D35: brightness k of a row at the current 受光位置 relative to its lit end (受光位置 1): ratio of the OKLab L values,
// 1 when the lit end is black. ShadingMath.RowLightRatio mirrors it.
fn row_light_ratio(lightness: f32, lit_end_lightness: f32) -> f32 {
    if (lit_end_lightness <= 1e-4) {
        return 1.0;
    }
    return max(lightness / lit_end_lightness, 0.0);
}

// D21 / D35: base = palette color pulled by a toward the texture average color x k (OKLab, all three components), so
// the average keeps the row's shading; a = 0 is the plain palette color.
fn base_color(pal: vec3f, avg_lab: vec3f, k: f32, a: f32) -> vec3f {
    return mix(pal, avg_lab * k, a);
}

// D21 / D35: texture color detail relative to its average, scaled by t x mix(1, k, a) (OKLab). With a = 1, t = 1 the
// result is the texture color x k. ShadingMath.PaletteSurface mirrors base_color + apply_texture_detail.
fn apply_texture_detail(base: vec3f, albedo_lab: vec3f, avg_lab: vec3f, t: f32, k: f32, a: f32) -> vec3f {
    return base + (albedo_lab - avg_lab) * (t * mix(1.0, k, a));
}

// D35 lit: linear albedo x colored light through the 受光位置 exposure curve, per channel. ShadingMath.Lit mirrors it.
fn lit_color(albedo: vec3f, light: vec3f) -> vec3f {
    return albedo * (vec3f(1.0) - exp(-light * frame.light_scale));
}

// D21: blend toward the secondary row (moss, rust, dust) at the same light position.
fn blend_secondary_row(c: vec3f, row2: u32, light_pos: f32, w2: f32) -> vec3f {
    if (w2 <= 0.0) {
        return c;
    }
    return mix(c, sample_palette(row2, light_pos), w2);
}

// Decal secondary rows (gbuffer.decal r/g/b): same blend as the material secondary row, layered in channel order.
fn blend_decal_row(c: vec3f, row: u32, light_pos: f32, w: f32) -> vec3f {
    if (row == NO_ROW || w <= 0.0) {
        return c;
    }
    return mix(c, sample_palette(row, light_pos), w);
}

// D22：半影与分界带混向该行边缘色列
fn edge_color_mix(c: vec3f, row: u32, edge: f32) -> vec3f {
    return mix(c, palette_row(row).edge, edge);
}

