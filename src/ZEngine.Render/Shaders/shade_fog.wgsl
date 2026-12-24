// 雾 shared by FogApply (deferred) and forward objects (D32, D35), after common.wgsl and scene_common.wgsl: reading
// the integrated froxel volume at a pixel and a camera distance, the fog cap and the color of the in-scatter. The volume
// and its sampler are function parameters, so each pass binds them where it likes (FroxelResources.IntegratedView and
// .Sampler). The volume holds luminance per component (sun, lamp, ambient); each becomes color here (spec 13.2):
// v = 1 - exp(-S_i x fog.palette_scale), sun / lamp v_q = soft_stair(v) with vol.sun_* / vol.lamp_* (ambient v_q = v),
// S_i' = -ln(1 - min(v_q, 0.9999)) / palette_scale (identity at stepping 0), color = hue(row_i, v_q) x S_i' with rows
// vol_sun / vol_lamp / fog (RampMath.StepComponent mirrors the mapping). Fog cap (P3) on the sum: T_c = max(T, 1 - fog.max),
// S_c = S (1 - T_c) / (1 - T) (FroxelMath.Cap mirrors it).
// Where regions have palettes of their own the volume is twice as deep: behind the luminances lies the color, which
// froxel_integrate.wgsl gave the air slice by slice with the palettes of the place it is in (colored_volume).
// A forward object fogs itself, because FogApply ran before it was drawn (D35):
//   opaque or alpha-blended (premultiplied color c, opacity a): c x T_c + S_c x a
//   additive:                                                    c x T_c   (the in-scatter is already in the background)

// Levels of a volumetric component: vol.*_steps when >= 2, else the row's ramp.steps; 0 = no stepping (row missing or
// ramp.steps 0).
fn component_levels(row: u32, steps: u32) -> u32 {
    if (steps >= 2u) {
        return steps;
    }
    if (row == NO_ROW) {
        return 0u;
    }
    return palette_row(row).steps;
}

// Color of one in-scatter component S (luminance): stepped in palette-position space, hue of the row at that position.
fn component_color(inscatter: f32, row: u32, levels: u32, stepping: f32) -> vec3f {
    let value = max(inscatter, 0.0);
    if (value <= 0.0) {
        return vec3f(0.0);
    }
    if (fog.palette_scale <= 0.0) {
        return palette_hue(row, 0.0) * value;
    }
    let v = 1.0 - exp(-value * fog.palette_scale);
    if (levels < 2u || stepping <= 0.0) {
        return palette_hue(row, v) * value;
    }
    let stepped = soft_stair(v, levels, stepping, 0.0);
    let stepped_value = -log(1.0 - min(stepped, 0.9999)) / fog.palette_scale;
    return palette_hue(row, stepped) * stepped_value;
}

// Integrated volume at an unjittered pixel and camera distance d: rgb = in-scatter luminance (sun, lamp, ambient) from
// the camera to there, a = transmittance. Continuous slice s = ln(d / near) / ln(far / near) x slices; integrated texel k
// holds the value at the end of slice k (s = k + 1), so the volume is sampled trilinearly at w = (s - 0.5) / slices and
// faded toward (no in-scatter, T = 1) in front of the first slice end.
fn fog_volume(volume: texture_3d<f32>, volume_sampler: sampler, pixel: vec2f, d: f32) -> vec4f {
    let s = distance_slice(d);
    let v = volume_texel(volume, volume_sampler, pixel, s, 0.0);
    if (s < 1.0) {
        return mix(vec4f(0.0, 0.0, 0.0, 1.0), v, max(s, 0.0));
    }
    return v;
}

// Trilinear sample at slice coordinate s of the slices from first on, clamped to them.
fn volume_texel(volume: texture_3d<f32>, volume_sampler: sampler, pixel: vec2f, s: f32, first: f32) -> vec4f {
    let uv = pixel / (vec2f(f32(fog.grid_x), f32(fog.grid_y)) * fog.tile_px);
    let w = min(max(s, 1.0), f32(fog.slices)) - 0.5;
    return textureSampleLevel(volume, volume_sampler, vec3f(uv, (first + w) / f32(textureDimensions(volume).z)), 0.0);
}

fn colored_volume(volume: texture_3d<f32>) -> bool {
    return textureDimensions(volume).z > fog.slices;
}

// The fog over one pixel: capped transmittance T_c and the colored, capped in-scatter S_c.
struct FogSample {
    transmittance: f32,
    inscatter: vec3f,
}

// Color of an in-scatter (sun, lamp, ambient luminance) in the palettes set by use_palette_at.
fn inscatter_color(s: vec3f) -> vec3f {
    var rgb = component_color(s.r, fog.sun_row, component_levels(fog.sun_row, fog.sun_steps), fog.sun_stepping);
    rgb = rgb + component_color(s.g, fog.lamp_row, component_levels(fog.lamp_row, fog.lamp_steps), fog.lamp_stepping);
    return rgb + component_color(s.b, fog.fog_row, 0u, 0.0);
}

fn fog_cap(transmittance: f32, inscatter_rgb: vec3f) -> FogSample {
    let t = clamp(transmittance, 0.0, 1.0);
    let t_c = max(t, 1.0 - fog.max_fog);
    return FogSample(t_c, inscatter_rgb * (1.0 - t_c) / max(1.0 - t, 1e-5));
}

// The fog at an unjittered pixel from the camera to distance d.
fn fog_sample(volume: texture_3d<f32>, volume_sampler: sampler, pixel: vec2f, d: f32) -> FogSample {
    let v = fog_volume(volume, volume_sampler, pixel, d);
    if (!colored_volume(volume)) {
        return fog_cap(v.a, inscatter_color(v.rgb));
    }
    let s = distance_slice(d);
    let color = volume_texel(volume, volume_sampler, pixel, s, f32(fog.slices)).rgb;
    return fog_cap(v.a, max(color, vec3f(0.0)) * clamp(s, 0.0, 1.0));
}

// Capped transmittance alone (additive objects, particles).
fn fog_transmittance(volume: texture_3d<f32>, volume_sampler: sampler, pixel: vec2f, d: f32) -> f32 {
    return max(clamp(fog_volume(volume, volume_sampler, pixel, d).a, 0.0, 1.0), 1.0 - fog.max_fog);
}

// Fog in front of a sky panel: sky.fog_bias more of it lies in the scenery behind (T^(1 + bias), same color, same cap),
// and the panel gets sky.fog of the whole. FogMath.Sky mirrors it.
fn sky_fog(f: FogSample) -> FogSample {
    let t = max(pow(f.transmittance, 1.0 + frame.sky_fog_bias), min(f.transmittance, 1.0 - fog.max_fog));
    var s = f.inscatter;
    if (f.transmittance < 0.9999) {
        s = s * (1.0 - t) / (1.0 - f.transmittance);
    }
    return FogSample(mix(1.0, t, frame.sky_fog), s * frame.sky_fog);
}

// Forward objects, fragment stage: the fog between the camera and world point p drawn at frag (@builtin(position).xy).
// The volume is in the unjittered view, so the jittered pixel is moved back by frame.jitter. No fog while fog is off.
fn forward_fog(volume: texture_3d<f32>, volume_sampler: sampler, frag: vec2f, p: vec3f) -> FogSample {
    if (fog.enabled == 0u) {
        return FogSample(1.0, vec3f(0.0));
    }
    return fog_sample(volume, volume_sampler, frag - frame.jitter, length(p - frame.camera_pos));
}
