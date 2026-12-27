// 受光: what one light gives one point, the only place it is written. After common.wgsl and scene_common.wgsl. Which
// lights to walk is in cluster.wgsl (lights_at, lights_near). Every light loop of the engine is built from this file:
//   surfaces (lighting.wgsl, shade_surface.wgsl of forward objects, the grass sheet): light_reach (direction, range window / d²,
//     cone) x cookie (scene_common.wgsl) x light_shadow (shadow maps with a normal offset, PCF / PCSS) x the caller's N·L;
//   volumes (froxel_inject.wgsl, particles): volume_light for a point or spot light (the same falloff, one shadow-map
//     comparison, cookie), cascade_visibility for the main light, x the caller's phase function. No normal, no filter.
// Both ends call light_falloff and local_texel, so a lamp reaches the air as far as the wall beside it.
// Uses the scene bind group (group 0) only. The probes and the ambient floor are in
// scene_common.wgsl; screen-space AO, capsules and the contact shadow stay in lighting.wgsl (they read the G-buffer).

// 16-point Poisson disk (unit radius).
var<private> POISSON: array<vec2f, 16> = array<vec2f, 16>(
    vec2f(-0.94201624, -0.39906216), vec2f(0.94558609, -0.76890725), vec2f(-0.09418410, -0.92938870), vec2f(0.34495938, 0.29387760),
    vec2f(-0.91588581, 0.45771432), vec2f(-0.81544232, -0.87912464), vec2f(-0.38277543, 0.27676845), vec2f(0.97484398, 0.75648379),
    vec2f(0.44323325, -0.97511554), vec2f(0.53742981, -0.47373420), vec2f(-0.26496911, -0.41893023), vec2f(0.79197514, 0.19090188),
    vec2f(-0.24188840, 0.99706507), vec2f(-0.81409955, 0.91437590), vec2f(0.19984126, 0.78641367), vec2f(0.14383161, -0.14100790));

// 16-tap Poisson PCF rotated per pixel by the per-frame IGN (TAA averages the rotations); each tap is a hardware 2x2
// comparison. 蓝噪声纹理待 S4
fn pcf(map: texture_depth_2d_array, layer: u32, uv: vec2f, depth: f32, radius_uv: f32, rotation: vec2f) -> f32 {
    var sum = 0.0;
    for (var i = 0u; i < 16u; i = i + 1u) {
        let o = POISSON[i];
        let r = vec2f(o.x * rotation.x - o.y * rotation.y, o.x * rotation.y + o.y * rotation.x);
        sum = sum + textureSampleCompareLevel(map, shadow_sampler, uv + r * radius_uv, layer, depth);
    }
    return sum / 16.0;
}

// PCSS (main light): 16-tap blocker search within pcss_max_px texels (plain depth reads), penumbra width in meters
// (receiver - mean blocker depth) × 2 tan(angle_eff / 2) (shadow.sun_tan: light.sun_angle_deg × k(shadow.edge_softness)), returned as a PCF radius in texels clamped to
// [pcf_radius, pcss_max_px]; -1 = no blocker (fully lit).
fn pcss_radius(c: u32, q: vec3f, rotation: vec2f) -> f32 {
    let size = shadow.cascade_size;
    let center = q.xy * size;
    let last = vec2i(i32(size) - 1);
    var sum = 0.0;
    var count = 0.0;
    for (var i = 0u; i < 16u; i = i + 1u) {
        let o = POISSON[i];
        let r = vec2f(o.x * rotation.x - o.y * rotation.y, o.x * rotation.y + o.y * rotation.x);
        let texel = clamp(vec2i(floor(center + r * shadow.pcss_max_px)), vec2i(0), last);
        let d = textureLoad(shadow_cascades, texel, c, 0);
        if (d < q.z) {
            sum = sum + d;
            count = count + 1.0;
        }
    }
    if (count == 0.0) {
        return -1.0;
    }
    let penumbra = (q.z - sum / count) * shadow.cascade_depth_range[c] * shadow.sun_tan;
    return clamp(penumbra / shadow.cascade_texel[c], shadow.pcf_radius, shadow.pcss_max_px);
}

fn sample_cascade(c: u32, p: vec3f, n: vec3f, rotation: vec2f) -> f32 {
    let offset_p = p + n * (shadow.offset_per_texel * shadow.cascade_texel[c]);
    let q = project(shadow.cascade_view_proj[c], offset_p);
    if (q.z < 0.0) {
        return 1.0;
    }
    var radius = shadow.pcf_radius;
    if (shadow.pcss != 0u) {
        radius = pcss_radius(c, q, rotation);
        if (radius < 0.0) {
            return 1.0;
        }
    }
    return pcf(shadow_cascades, c, q.xy, q.z, radius / shadow.cascade_size, rotation);
}

// Main light shadow factor; blends linearly into the next cascade over the last 10% of each cascade and fades to lit
// over the last 10% of the last one.
fn main_shadow(p: vec3f, n: vec3f, view_depth: f32, rotation: vec2f) -> f32 {
    let c = cascade_at(p, view_depth);
    if (c >= shadow.cascade_count) {
        return 1.0;
    }
    var start = 0.0;
    if (c > 0u) {
        start = shadow.cascade_far[c - 1u];
    }
    let end = shadow.cascade_far[c];
    let blend_start = end - 0.1 * (end - start);
    var s = sample_cascade(c, p, n, rotation);
    if (view_depth <= blend_start) {
        return s;
    }
    let f = (view_depth - blend_start) / (end - blend_start);
    var next = 1.0;
    if (c + 1u < shadow.cascade_count) {
        next = sample_cascade(c + 1u, p, n, rotation);
    }
    return mix(s, next, f);
}

// Where a local light's shadow map shows p: q = (uv, depth) in that layer of shadow.local, q.z < 0 = outside of it.
struct LocalShadowTexel {
    q: vec3f,
    layer: u32,
}

fn local_texel(light: Light, at: vec3f) -> LocalShadowTexel {
    var layer = light.shadow_layer;
    if (light.kind == 1u) {
        layer = layer + cube_face(at - light.position);
    }
    return LocalShadowTexel(project(local_view_proj[layer], at), layer);
}

// For a surface: looked up a little off it along its normal, further where a texel of the map covers more of it.
fn local_shadow_texel(light: Light, p: vec3f, n: vec3f) -> LocalShadowTexel {
    let dist = length(p - light.position);
    return local_texel(light, p + n * (shadow.offset_per_texel * light.shadow_texel_per_meter * dist));
}

fn local_shadow(light: Light, p: vec3f, n: vec3f, rotation: vec2f) -> f32 {
    let texel = local_shadow_texel(light, p, n);
    if (texel.q.z < 0.0) {
        return 1.0;
    }
    return pcf(shadow_local, texel.layer, texel.q.xy, texel.q.z, shadow.pcf_radius / shadow.local_size, rotation);
}

// Direction from p toward a light and how much of it arrives: 1 for a directional light, else the range window over
// d², times the cone of a spot.
struct LightReach {
    l: vec3f,
    atten: f32,
}

// The falloff itself. range: where the window closes (0 = never); nearest2: the smallest d² counted, which keeps 1 / d²
// finite at the light; body2: size² of a glowing body, which flattens the peak (0 = a point).
fn light_falloff(light: Light, p: vec3f, range: f32, nearest2: f32, body2: f32) -> LightReach {
    var l: vec3f;
    var atten = 1.0;
    if (light.kind == 0u) {
        l = -light.direction;
    } else {
        let to_light = light.position - p;
        let d2 = max(dot(to_light, to_light), nearest2);
        let dist = sqrt(d2);
        l = to_light / dist;
        atten = range_window(dist, range) / (d2 + body2);
        if (light.kind == 2u) {
            atten = atten * smoothstep(light.outer_cos, light.inner_cos, dot(-l, light.direction));
        }
    }
    return LightReach(l, atten);
}

// Surfaces: light.range and the light's size, down to 1 cm from the light.
fn light_reach(light: Light, p: vec3f) -> LightReach {
    return light_falloff(light, p, light.range, 1e-4, light.size * light.size);
}

// Volumes: down to 10 cm (a sample inside a lamp would outshine the picture). The fog passes light.vol_range and no
// size, the particles light.range and light.size.
fn volume_reach(light: Light, p: vec3f, range: f32, size: f32) -> LightReach {
    return light_falloff(light, p, range, 0.01, size * size);
}

// light.vol_range, or light.range when it is not set.
fn volume_range(light: Light) -> f32 {
    if (light.vol_range > 0.0) {
        return light.vol_range;
    }
    return light.range;
}

// Main light visibility of a point in the air: one hardware 2x2 comparison in cascade c (cascade_at or cascade_index
// of the point, the caller's choice), 1 beyond the cascades.
fn cascade_visibility(c: u32, p: vec3f) -> f32 {
    if (c >= shadow.cascade_count) {
        return 1.0;
    }
    let q = project(shadow.cascade_view_proj[c], p);
    if (q.z < 0.0) {
        return 1.0;
    }
    return textureSampleCompareLevel(shadow_cascades, shadow_sampler, q.xy, c, q.z);
}

// Point / spot light visibility of a point in the air: one comparison; outside a spot's frustum is outside its cone.
fn local_visibility(light: Light, p: vec3f) -> f32 {
    let texel = local_texel(light, p);
    if (texel.q.z < 0.0) {
        return select(1.0, 0.0, light.kind == 2u);
    }
    return textureSampleCompareLevel(shadow_local, shadow_sampler, texel.q.xy, texel.layer, texel.q.z);
}

// What a point or spot light gives a point in the air, before the phase function: the direction toward it, the falloff
// and visibility x cookie (1 for a light without a shadow map; not looked up where the falloff is 0).
struct VolumeLight {
    l: vec3f,
    atten: f32,
    visibility: f32,
}

fn volume_light(index: u32, light: Light, p: vec3f, range: f32, size: f32) -> VolumeLight {
    let reach = volume_reach(light, p, range, size);
    var visibility = 1.0;
    if (reach.atten > 0.0 && light.shadowed != 0u) {
        visibility = local_visibility(light, p);
        if (light.kind == 2u) {
            visibility = visibility * cookie(index, light, p);
        }
    }
    return VolumeLight(reach.l, reach.atten, visibility);
}

// Shadow-map factor of a light at a surface point with normal n: the cascades (PCSS) for a directional light, its own
// map for a local one; 1 for a light without a shadow map this frame. rotation = (cos, sin) of the per-pixel PCF angle.
fn light_shadow(light: Light, p: vec3f, n: vec3f, view_depth: f32, rotation: vec2f) -> f32 {
    if (light.shadowed == 0u) {
        return 1.0;
    }
    if (light.kind == 0u) {
        return main_shadow(p, n, view_depth, rotation);
    }
    return local_shadow(light, p, n, rotation);
}
