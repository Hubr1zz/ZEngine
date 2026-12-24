// Frame step FroxelInject (FroxelPass, compute, 4x4x4 groups): one thread per froxel (x, y = froxel.tile_px pixel
// tiles, z = exponential distance slice). The froxel is lit at a point moved by this dispatch's Halton jitter:
// medium sigma_t = fog.density + fog.height_density x exp(-(y - height_base) x height_falloff) (exponent clamped to
// +-30), sigma_s = sigma_t x fog.albedo. Light (scalar, x exposure): main light = one cascade comparison at p moved by
// this dispatch's disc point (light-space radius d_src x tan(angle_eff / 2), rotated per froxel; vol.edge_softness, so
// the converge / temporal average softens the shadow edges) x soft louver cookie (penumbra from fog.vol_sun_tan, widened
// to half the froxel's light-space footprint) x two-lobe Henyey-Greenstein x vol_intensity; shadowed point / spot lights
// as in lighting (vol_range, range window / d², cone, spot cookie) x phase x vol_intensity; ambient = probe mean radiance
// (isotropic, validity-weighted) x fog.ambient_scale + luminance(light.ambient). Stored per component (spec 13.2, hue
// and stepping happen in fog apply): rgba = (sigma_s L_sun, sigma_s L_lamp, sigma_s L_amb) x fog.inscatter_scale,
// a = sigma_t, blended with the history: same froxel while converging (exact mean of the jitter samples), else the froxel center reprojected
// into the previous frame's volume (outside it = no history). FP16 guards: sigma_t <= MAX_SIGMA_T, a history texel with
// a non-finite or out-of-range component is dropped (current sample alone), the stored value is clamped to [0, MAX_STORED].
// common.wgsl and scene_common.wgsl are prepended at load time.

struct FroxelDispatch {
    jitter: vec3f,                // froxel units, [-0.5, 0.5)
    history_weight: f32,          // out = mix(current, history, weight)
    history_mode: u32,            // 0 none, 1 same froxel (converge), 2 reprojected
    _pad0: u32,
    disc: vec2f,                  // unit-disc offset of the sun shadow lookup (RampMath.Disc)
}

@group(1) @binding(0) var history: texture_3d<f32>;
@group(1) @binding(1) var history_sampler: sampler;
@group(1) @binding(2) var scatter_out: texture_storage_3d<rgba16float, write>;
@group(1) @binding(3) var<uniform> dispatch: FroxelDispatch;

fn phase(cos_theta: f32) -> f32 {
    return mix(hg_phase(cos_theta, fog.phase_back), hg_phase(cos_theta, fog.phase_forward), fog.phase_mix);
}

// Main light visibility of a point in the air: cascade by view depth, one hardware comparison.
fn sun_visibility(p: vec3f) -> f32 {
    let c = cascade_index(dot(p - frame.camera_pos, shadow.camera_forward));
    if (c >= shadow.cascade_count) {
        return 1.0;
    }
    let q = project(shadow.cascade_view_proj[c], p);
    if (q.z < 0.0) {
        return 1.0;
    }
    return textureSampleCompareLevel(shadow_cascades, shadow_sampler, q.xy, c, q.z);
}

// Point / spot light visibility; outside a spot's frustum is outside its cone.
fn local_visibility(light: Light, p: vec3f) -> f32 {
    var layer = light.shadow_layer;
    if (light.kind == 1u) {
        layer = layer + cube_face(p - light.position);
    }
    let q = project(local_view_proj[layer], p);
    if (q.z < 0.0) {
        return select(1.0, 0.0, light.kind == 2u);
    }
    return textureSampleCompareLevel(shadow_local, shadow_sampler, q.xy, layer, q.z);
}

// Sun shadow lookup point: p moved within the light-space plane by the dispatch's disc point scaled to the penumbra
// radius d_src x tan(angle_eff / 2), the disc rotated per froxel (hash of the cell) so neighbours do not shift together.
// vol.edge_softness = 0 gives radius 0 (the plain lookup).
fn soft_shadow_point(light: Light, p: vec3f, cell: vec3u) -> vec3f {
    let radius = louver_distance(light, p) * 0.5 * fog.vol_sun_tan;
    if (radius <= 0.0) {
        return p;
    }
    let angle = 2.0 * PI * ign(vec2f(cell.xy) + 7.31 * f32(cell.z));
    let c = cos(angle);
    let s = sin(angle);
    let d = vec2f(dispatch.disc.x * c - dispatch.disc.y * s, dispatch.disc.x * s + dispatch.disc.y * c) * radius;
    let axis_x = vec3f(shadow.light_rotation[0].x, shadow.light_rotation[1].x, shadow.light_rotation[2].x);
    let axis_y = vec3f(shadow.light_rotation[0].y, shadow.light_rotation[1].y, shadow.light_rotation[2].y);
    return p + axis_x * d.x + axis_y * d.y;
}

// Share of the froxel footprint used as the cookie's anti-alias filter width: the jittered samples (16 per converge,
// temporal afterwards) already average across the froxel, so the full footprint would blur the stripes twice.
const COOKIE_FOOTPRINT_SCALE: f32 = 0.5;

// Size of the froxel around g along the main light's cookie axis, in cookie texels.
fn cookie_footprint(g: vec3f, p: vec3f, texels: f32) -> f32 {
    let axis = vec3f(shadow.light_rotation[0].y, shadow.light_rotation[1].y, shadow.light_rotation[2].y);
    let ex = froxel_world(g + vec3f(1.0, 0.0, 0.0)) - p;
    let ey = froxel_world(g + vec3f(0.0, 1.0, 0.0)) - p;
    let ez = froxel_world(g + vec3f(0.0, 0.0, 1.0)) - p;
    return (abs(dot(axis, ex)) + abs(dot(axis, ey)) + abs(dot(axis, ez))) * texels;
}

// Extinction cap (1/m): keeps sigma_s x light and the integration far from the rgba16float range.
const MAX_SIGMA_T: f32 = 1e3;

// Largest stored component (rgba16float max is 65504).
const MAX_STORED: f32 = 6e4;

// False for a history texel with a NaN, infinite or out-of-range component (NaN compares false).
fn usable_history(value: vec4f) -> bool {
    return all(abs(value) <= vec4f(MAX_STORED));
}

// History of the froxel center (unjittered) in the previous frame's volume; w < 0 = outside.
fn reprojected_history(center: vec3f) -> vec4f {
    let clip = fog.prev_view_proj * vec4f(center, 1.0);
    if (clip.w <= 0.0) {
        return vec4f(-1.0);
    }
    let ndc = clip.xy / clip.w;
    let pixel = vec2f(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5) * frame.viewport;
    let grid = vec2f(f32(fog.grid_x), f32(fog.grid_y));
    let uvw = vec3f(pixel / fog.tile_px / grid, distance_slice(length(center - fog.prev_camera_pos)) / f32(fog.slices));
    if (any(uvw < vec3f(0.0)) || any(uvw > vec3f(1.0))) {
        return vec4f(-1.0);
    }
    return textureSampleLevel(history, history_sampler, uvw, 0.0);
}

@compute @workgroup_size(4, 4, 4)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    if (id.x >= fog.grid_x || id.y >= fog.grid_y || id.z >= fog.slices) {
        return;
    }
    let cell = vec3f(id) + 0.5;
    let g = cell + dispatch.jitter;
    let p = froxel_world(g);
    let view_dir = normalize(p - frame.camera_pos);

    let height = clamp(-(p.y - fog.height_base) * fog.height_falloff, -30.0, 30.0);
    let sigma_t = min(fog.density + fog.height_density * exp(height), MAX_SIGMA_T);
    let sigma_s = sigma_t * fog.albedo;

    var l_sun = 0.0;
    var l_lamp = 0.0;
    for (var i = 0u; i < frame.light_count; i = i + 1u) {
        let light = lights[i];
        if (light.shadowed == 0u) {
            continue;
        }
        let luminous = luminance(light.color) * light.intensity * frame.exposure * light.vol_intensity;
        if (light.kind == 0u) {
            if (i != shadow.main_light) {
                continue;
            }
            var vis = sun_visibility(soft_shadow_point(light, p, id));
            if (vis > 0.0 && light.cookie_layer != 0u) {
                let texels = light.cookie_scale * f32(textureDimensions(light_cookies).y);
                vis = vis * louver_cookie(light, p, COOKIE_FOOTPRINT_SCALE * cookie_footprint(g, p, texels), fog.vol_sun_tan);
            }
            l_sun = l_sun + luminous * vis * phase(dot(light.direction, -view_dir));
            continue;
        }
        let from_light = p - light.position;
        let d2 = max(dot(from_light, from_light), 0.01);
        let d = sqrt(d2);
        let l = from_light / d;
        var range = light.range;
        if (light.vol_range > 0.0) {
            range = light.vol_range;
        }
        var atten = range_window(d, range) / d2;
        if (light.kind == 2u) {
            atten = atten * smoothstep(light.outer_cos, light.inner_cos, dot(l, light.direction));
        }
        if (atten <= 0.0) {
            continue;
        }
        var vis = local_visibility(light, p);
        if (light.kind == 2u) {
            vis = vis * cookie(i, light, p);
        }
        l_lamp = l_lamp + luminous * atten * vis * phase(dot(l, -view_dir));
    }

    var l_amb = luminance(frame.ambient);
    let probe = sample_probes(p, vec3f(0.0), false);
    if (probe.valid) {
        l_amb = l_amb + probe.mean_radiance * fog.ambient_scale;
    }

    var result = vec4f(sigma_s * fog.inscatter_scale * vec3f(l_sun, l_lamp, l_amb), sigma_t);

    if (dispatch.history_mode == 1u) {
        let previous = textureLoad(history, vec3i(id), 0);
        if (usable_history(previous)) {
            result = mix(result, previous, dispatch.history_weight);
        }
    } else if (dispatch.history_mode == 2u) {
        let previous = reprojected_history(froxel_world(cell));
        if (previous.a >= 0.0 && usable_history(previous)) {
            result = mix(result, previous, dispatch.history_weight);
        }
    }
    textureStore(scatter_out, vec3i(id), clamp(result, vec4f(0.0), vec4f(MAX_STORED)));
}
