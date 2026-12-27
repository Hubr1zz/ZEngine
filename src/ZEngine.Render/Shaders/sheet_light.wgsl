// Grass sheet: every light of the scene but the main one, which has its own look in canopy_color: spots, points and further
// directional lights. The pieces are the engine's: the cluster cell, light_reach, local_shadow_texel, cookie, transmitted and the
// curve light_position (cluster.wgsl, shade_light.wgsl, transmission.wgsl, shade_palette.wgsl), so a lamp reaches the grass
// as far and as bright as the ground beside it. The result is a place on the sheet's own ramps, not a color (D21); only
// light.tint dyes. After sheet_root.wgsl. SHEET_LIGHTS is set by GrassSheetDrawPass: false in a scene without such a light,
// which then draws as if this file did not exist.

const LIGHT_HORIZON = 0.25;     // how far (sine) a light may be below the slope a blade stands on before the ground hides it

struct SheetLight {
    front: f32,     // 0..1 like the sun: light on the side of the blades the camera sees
    through: f32,   // 0..1: light that comes through them
    dye: vec3f,     // light.tint
}

fn screen_light(a: f32, b: f32) -> f32 {
    return a + b * (1.0 - a);
}

// Shadow of the scene's objects from a spot or point light, 1 = lit. The grass is in no shadow map, so it needs neither an
// offset along the normal nor transmission_point. Four 2 x 2 comparisons in place of the 16 of light_shadow: the grass is
// drawn over itself several times and its blades hide the difference, which would cost half a millisecond a lamp (docs/草浪.md).
fn lamp_shadow(light: Light, world: vec3f) -> f32 {
    if (light.shadowed == 0u || light.kind == 0u) {
        return 1.0;
    }
    let texel = local_shadow_texel(light, world, vec3f(0.0));
    if (texel.q.z < 0.0) {
        return 1.0;
    }
    let r = 0.5 * shadow.pcf_radius / shadow.local_size;
    var sum = textureSampleCompareLevel(shadow_local, shadow_sampler, texel.q.xy + vec2f(-r, -r), texel.layer, texel.q.z);
    sum += textureSampleCompareLevel(shadow_local, shadow_sampler, texel.q.xy + vec2f(r, -r), texel.layer, texel.q.z);
    sum += textureSampleCompareLevel(shadow_local, shadow_sampler, texel.q.xy + vec2f(-r, r), texel.layer, texel.q.z);
    sum += textureSampleCompareLevel(shadow_local, shadow_sampler, texel.q.xy + vec2f(r, r), texel.layer, texel.q.z);
    return 0.25 * sum;
}

// p, slope (of the terrain) and tangent (of the blade, up for a surface that stands for grass) are in the sheet's space;
// depth: m below the top of the grass; on_field: the waves of the sheet turn the light too.
fn sheet_light(p: vec3f, frag: vec2f, slope: vec2f, tangent: vec3f, depth: f32, on_field: bool) -> SheetLight {
    var result = SheetLight(0.0, 0.0, vec3f(0.0));
    let world = vec3f(p.xy, -p.z);
    let walk = lights_at(frag, world);
    var ready = false;
    var ground: vec3f;
    var canopy: vec3f;
    var side: vec3f;
    var front = vec3f(0.0);
    var through = vec3f(0.0);
    for (var k = 0u; k < walk.count; k++) {
        let i = walked_light(walk, k);
        if (i == shadow.main_light) {
            continue;
        }
        let light = lights[i];
        let reach = light_reach(light, world);
        if (reach.atten <= 0.0) {
            continue;
        }
        if (!ready) {
            ready = true;
            ground = normalize(vec3f(-slope.x, 1.0, -slope.y));
            canopy = normalize(vec3f(-slope.x * sheet.p.terrain_contrast, 1.0, -slope.y * sheet.p.terrain_contrast));
            if (on_field) {
                canopy = sheet_normal(p.xz, slope);
            }
            // The side of the blade turned to the camera, together with the way the sheet faces there.
            let view_direction = normalize(sheet.camera - p);
            side = normalize(normalize(view_direction - tangent * dot(view_direction, tangent) + vec3f(0.0, 1e-4, 0.0)) + canopy);
        }
        let l = vec3f(reach.l.xy, -reach.l.z);
        // Blades stand every way around, so a light is never edge-on to all of them: a part shows its lit side, the rest lets
        // it through, and there is no dark ring between the two.
        let along = dot(tangent, l);
        let caught = max(sqrt(sheet_saturate(1.0 - along * along)), dot(canopy, l)) * smoothstep(-LIGHT_HORIZON, 0.0, dot(ground, l));
        let toward = 0.5 + 0.5 * dot(side, l);
        let path = depth / max(l.y, 0.15) * 0.35;
        let shown = caught * toward;
        let passed = transmitted(-caught * (1.0 - toward), sheet.p.transmission * exp(-path * sheet.p.transmission_density));
        if (shown + passed <= 0.0) {
            continue;
        }
        let incident = light.color * (light.intensity * frame.exposure * reach.atten * cookie(i, light, world) * lamp_shadow(light, world));
        front += incident * shown;
        through += incident * passed;
        result.dye += incident * ((shown + passed) * light.tint);
    }
    result.front = light_position(luminance(front));
    result.through = light_position(luminance(through));
    return result;
}
