// D33 highlight of shading = lit materials with specular > 0 (.materials specular, roughness), called from lighting.wgsl.
// Every light of the pixel gives a Blinn-Phong highlight, times its range, shadow and cookie. Where no direct light arrives, the
// probes give a wide one from their brightest direction plus the light they see along the mirror direction, stronger at grazing
// angles: a stand-in for the reflection probes of D33, far too smooth to show an image of the room.
// The light goes through the exposure curve of lit_color before it is shaped into the highlight: a strong lamp makes it brighter
// up to specular x tint, not wider.
// The color of the light stays; the texture tints it, so rust and dirt darker than avg_color shine less.
// Prepended after shade_palette.wgsl by LightingPass; with specular = 0 nothing here runs.

const SPECULAR_ENVIRONMENT: f32 = 0.12;   // share of the mirrored probe light when looking straight at the surface
const SPECULAR_PROBE_WIDEN: f32 = 0.5;    // the probe highlight has this share of the exponent: an L1 field has no sharp light

// Blinn-Phong exponent of a perceptual roughness (0.1..1): 2 / roughness^4 - 2.
fn specular_power(roughness: f32) -> f32 {
    let a = roughness * roughness;
    return max(2.0 / (a * a) - 2.0, 1.0);
}

// l toward the light, view_dir from the camera to the point.
fn specular_lobe(n: vec3f, l: vec3f, view_dir: vec3f, power: f32) -> f32 {
    let half_way = l - view_dir;
    let ndh = saturate(dot(n, half_way) / max(length(half_way), 1e-4));
    return pow(ndh, power) * saturate(dot(n, l) * 4.0);
}

// Light on the display scale of lit_color, 0..1 per channel.
fn specular_exposed(light: vec3f) -> vec3f {
    return vec3f(1.0) - exp(-light * frame.light_scale);
}

// Light of the probes that the surface mirrors, on the display scale; arriving = hue of the indirect light x AO.
fn specular_indirect(p: vec3f, n: vec3f, view_dir: vec3f, probe: ProbeSample, power: f32, arriving: vec3f) -> vec3f {
    if (!probe.valid) {
        return vec3f(0.0);
    }
    let grazing = pow(1.0 - saturate(dot(n, -view_dir)), 3.0);
    let mirrored = specular_exposed(arriving * sample_probes(p, reflect(view_dir, n), true).irradiance) * mix(SPECULAR_ENVIRONMENT, 1.0, grazing);
    let directed = length(probe.lobe);
    if (directed < 1e-3) {
        return mirrored;
    }
    let highlight = specular_lobe(n, probe.lobe / directed, view_dir, max(power * SPECULAR_PROBE_WIDEN, 1.0));
    return mirrored + specular_exposed(arriving * (PI * probe.mean_radiance * min(directed, 1.0))) * highlight;
}

// Added to the finished lit color (linear); shine = the sum of the exposed highlights.
fn specular_color(mat: Material, albedo: vec3f, shine: vec3f) -> vec3f {
    let tint = min(albedo / max(luminance(mat.avg_color), 1e-3), vec3f(1.5));
    return tint * shine * mat.specular;
}
