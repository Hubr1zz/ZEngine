// fs_sky of the grass sheet (see sheet_screen.wgsl): the sheet's own gradient, its colors taken over by the atmosphere
// profiles (sky.row, sky.intensity) and fogged by sky.fog like a sky panel; without profiles as the .params say, no fog.
// common.wgsl, scene_common.wgsl (group 0) and shade_fog.wgsl are prepended.

@group(1) @binding(0) var<uniform> sheet: GrassSheet;
@group(1) @binding(1) var depth: texture_depth_2d;
@group(1) @binding(2) var froxel_volume: texture_3d<f32>;
@group(1) @binding(3) var froxel_sampler: sampler;

const HORIZON_FALLOFF = 32.0;   // the haze below the horizon is gone after about 5 degrees

// atmosphere_sky keeps colors within 0..1; brighter ones are scaled into it and back.
fn sky_color(own: vec3f) -> vec3f {
    let peak = max(max(own.r, max(own.g, own.b)), 1.0);
    return atmosphere_sky(own / peak) * peak;
}

fn sky(direction: vec3f) -> vec3f {
    let horizon = sky_color(sheet.sky_horizon.rgb);
    if (direction.y < 0.0) {
        return mix(sky_color(sheet.sky_ground.rgb), horizon, exp(direction.y * HORIZON_FALLOFF));
    }
    let color = mix(sky_color(sheet.sky_zenith.rgb), horizon, exp(-direction.y * sheet.sky_horizon.w));
    let toward_sun = dot(direction, vec3f(sheet.to_light.xy, -sheet.to_light.z));
    let disc = smoothstep(sheet.sky_zenith.w - 4e-4, sheet.sky_zenith.w, toward_sun) * min(sheet.daylight.x, 1.0);
    return mix(color, vec3f(1.0), disc);
}

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
    if (textureLoad(depth, vec2i(frag.xy), 0) < 1.0) {
        discard;
    }
    let ndc = vec2f(frag.x / frame.viewport.x * 2.0 - 1.0, 1.0 - frag.y / frame.viewport.y * 2.0);
    let far = frame.inv_view_proj * vec4f(ndc, 1.0, 1.0);
    let color = sky(normalize(far.xyz / far.w - frame.camera_pos));
    if (fog.enabled == 0u || frame.sky_fog <= 0.0) {
        return vec4f(color, 1.0);
    }
    let f = sky_fog(fog_sample(froxel_volume, froxel_sampler, frag.xy - frame.jitter, fog.far));
    return vec4f(color * f.transmittance + f.inscatter, 1.0);
}
