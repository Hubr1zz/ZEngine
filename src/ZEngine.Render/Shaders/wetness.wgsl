// D23 wet surfaces (the companion of the falling drips): per material wetness 0..1 (.materials wetness). Two terms, both
// called from lighting.wgsl and nothing else: wet_darkening lowers 受光位置 like water darkens a porous surface (the
// palette colors stay the palette's), wet_sheen adds a sharp highlight of the main light and wet_lamp_sheen one of every
// point and spot light on top of the palette color (like the D22 dye, after the palette). Strengths: wet.darken (frame.decal_params.z) and wet.sheen (.w).
// Prepended after scene_common.wgsl by LightingPass.

const WET_SPECULAR_POWER: f32 = 64.0;

// Factor on 受光位置: 1 - wetness x wet.darken.
fn wet_darkening(wetness: f32) -> f32 {
    return 1.0 - wetness * frame.decal_params.z;
}

// Main light (Blinn-Phong) highlight x shadow x cookie x wetness x wet.sheen, linear display units.
fn wet_sheen(p: vec3f, n: vec3f, wetness: f32, main_shadow: f32, main_cookie: f32) -> vec3f {
    return wet_sheen_power(p, n, wetness, main_shadow, main_cookie, WET_SPECULAR_POWER);
}

// wet_sheen with its own specular power (rain droplets use a sharper glint, rain.wgsl).
fn wet_sheen_power(p: vec3f, n: vec3f, wetness: f32, main_shadow: f32, main_cookie: f32, power: f32) -> vec3f {
    if (wetness <= 0.0 || frame.decal_params.w <= 0.0 || shadow.main_light >= frame.light_count) {
        return vec3f(0.0);
    }
    let light = lights[shadow.main_light];
    let spec = wet_lobe(p, n, -light.direction, power);
    return light.color * (light.intensity * frame.exposure * main_shadow * main_cookie * spec * wetness * frame.decal_params.w);
}

// Shape of the highlight a light gives a wet surface: Blinn-Phong, fading out where the light grazes. l toward the light.
fn wet_lobe(p: vec3f, n: vec3f, l: vec3f, power: f32) -> f32 {
    let h = normalize(l + normalize(frame.camera_pos - p));
    return pow(saturate(dot(n, h)), power) * saturate(dot(n, l) * 4.0);
}

// The same highlight of a point or spot light, added per light in the light loop of lighting.wgsl. incident: the light
// arriving (color x intensity x exposure x attenuation x cookie), lit: its shadow factor; the main light's share is
// wet_sheen. The color of the light stays, as in the main light's.
fn wet_lamp_sheen(p: vec3f, n: vec3f, l: vec3f, incident: vec3f, lit: f32, wetness: f32) -> vec3f {
    return incident * (lit * wet_lobe(p, n, l, WET_SPECULAR_POWER) * wetness * frame.decal_params.w);
}
