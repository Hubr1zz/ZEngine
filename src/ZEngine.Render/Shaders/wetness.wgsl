// D23 wet surfaces (the companion of the falling drips): per material wetness 0..1 (.materials wetness). Two terms, both
// called from lighting.wgsl and nothing else: wet_darkening lowers 受光位置 like water darkens a porous surface (the
// palette colors stay the palette's), wet_sheen adds a sharp highlight of the main light on top of the palette color
// (like the D22 dye, after the palette). Strengths: wet.darken (frame.decal_params.z) and wet.sheen (.w).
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
    let l = -light.direction;
    let h = normalize(l + normalize(frame.camera_pos - p));
    let spec = pow(saturate(dot(n, h)), power) * saturate(dot(n, l) * 4.0);
    return light.color * (light.intensity * frame.exposure * main_shadow * main_cookie * spec * wetness * frame.decal_params.w);
}
