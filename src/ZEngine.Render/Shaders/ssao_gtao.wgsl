// D22 小尺度 AO: small-radius ground-truth ambient occlusion (GTAO), one thread per full-resolution pixel, writes the
// visibility (1 = open) to the R channel of the RG8 (or RGBA8) texture ao.small read by the lighting pass. The G channel
// carries the main light's contact shadow visibility: copied from shadow.contact (contact_shadow.wgsl) while
// ao.contact_steps > 0, else 1, so lighting samples one texture for both. With ao.strength = 0 only that copy runs
// (R = 1). No denoise / blur: the
// slice and step noise is the per-frame IGN of scene_common.wgsl (frame_ign, frame number as seed) and TAA converges it.
// Prepended: common.wgsl, scene_common.wgsl (group 0: frame), ao_common.wgsl (Ao struct). Group 1 below.
//
// Ported from XeGTAO (XeGTAO_MainPass in Source/Rendering/Shaders/XeGTAO.hlsli, https://github.com/GameTechDev/XeGTAO):
//   Copyright (C) 2016-2021, Intel Corporation
//   SPDX-License-Identifier: MIT
//   Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
//   documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
//   rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
//   persons to whom the Software is furnished to do so, subject to the following conditions: The above copyright notice
//   and this permission notice shall be included in all copies or substantial portions of the Software.
//   THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
//   WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
//   COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
//   OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
// XeGTAO is based on Jimenez et al., "Practical Real-Time Strategies for Accurate Indirect Occlusion" (2016).
//
// Differences from XeGTAO: G-buffer normals instead of a normals pass; depth read per texel from the full-resolution
// hardware depth (no prefiltered viewspace-depth MIP chain: the radius is <= 0.3 m, so taps stay close); effect radius =
// ao.radius without the radius multiplier; no edges / denoise outputs, no bent normals; noise = frame IGN instead of the
// Hilbert-curve R2 sequence; acos instead of the fast-sqrt approximation; samples outside the screen clamp to the edge.

@group(1) @binding(0) var depth: texture_depth_2d;
@group(1) @binding(1) var gbuffer_normal: texture_2d<f32>;
@group(1) @binding(2) var<uniform> ao: Ao;
@group(1) @binding(3) var ao_out: texture_storage_2d<AO_FORMAT, write>;
@group(1) @binding(4) var contact_in: texture_2d<f32>;

const GTAO_PI_HALF: f32 = 1.5707963;
const SAMPLE_DISTRIBUTION_POWER: f32 = 2.0;   // XE_GTAO_DEFAULT_SAMPLE_DISTRIBUTION_POWER
const FALLOFF_RANGE: f32 = 0.615;             // XE_GTAO_DEFAULT_FALLOFF_RANGE
const FINAL_VALUE_POWER: f32 = 2.2;           // XE_GTAO_DEFAULT_FINAL_VALUE_POWER
const PIXEL_TOO_CLOSE: f32 = 1.3;             // pixelTooCloseThreshold

// XeGTAO_FastACos: input [-1, 1], output [0, pi] (Lagarde's polynomial; exact sqrt here).
fn fast_acos(in_x: f32) -> f32 {
    let x = abs(in_x);
    let res = (-0.156583 * x + GTAO_PI_HALF) * sqrt(max(1.0 - x, 0.0));
    return select(PI - res, res, in_x >= 0.0);
}

// View-space position in XeGTAO's convention (x right, y up, z = distance in front of the camera) of the pixel center
// of texel `coord`.
fn view_position(coord: vec2i) -> vec3f {
    let z = textureLoad(depth, coord, 0);
    let v = (ao.view * vec4f(world_position(vec2f(coord) + 0.5, z), 1.0)).xyz;
    return vec3f(v.x, v.y, -v.z);
}

@compute @workgroup_size(8, 8, 1)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    let size = vec2i(textureDimensions(ao_out));
    let pix = vec2i(id.xy);
    if (pix.x >= size.x || pix.y >= size.y) {
        return;
    }
    var contact = 1.0;
    if (ao.contact_steps > 0u) {
        contact = textureLoad(contact_in, pix, 0).r;
    }
    let center_z = textureLoad(depth, pix, 0);
    if (center_z >= 1.0 || ao.strength <= 0.0) {
        textureStore(ao_out, pix, vec4f(1.0, contact, 0.0, 1.0));
        return;
    }
    let world_normal = normalize(textureLoad(gbuffer_normal, pix, 0).xyz);
    let vn = (ao.view * vec4f(world_normal, 0.0)).xyz;
    let viewspace_normal = normalize(vec3f(vn.x, vn.y, -vn.z));

    // Move the center slightly toward the camera (XeGTAO: 0.99999 for FP32 depth).
    let pix_center_pos = view_position(pix) * 0.99999;
    let view_vec = normalize(-pix_center_pos);

    let effect_radius = ao.radius;
    let falloff_range = FALLOFF_RANGE * effect_radius;
    let falloff_from = effect_radius * (1.0 - FALLOFF_RANGE);
    let falloff_mul = -1.0 / falloff_range;
    let falloff_add = falloff_from / falloff_range + 1.0;

    let pixel = vec2f(pix);
    let noise_slice = frame_ign(pixel);
    let noise_sample = frame_ign(pixel + vec2f(47.0, 17.0));

    // Pixel size in view space at the center depth, radius in pixels.
    let screenspace_radius = effect_radius / (pix_center_pos.z * ao.pixel_scale);
    var visibility = clamp((10.0 - screenspace_radius) / 100.0, 0.0, 1.0) * 0.5;
    let min_s = PIXEL_TOO_CLOSE / screenspace_radius;
    let slice_count = f32(ao.slices);
    let steps_per_slice = f32(ao.steps);

    for (var slice = 0u; slice < ao.slices; slice = slice + 1u) {
        let slice_k = (f32(slice) + noise_slice) / slice_count;
        let phi = slice_k * PI;
        let cos_phi = cos(phi);
        let sin_phi = sin(phi);
        let omega = vec2f(cos_phi, -sin_phi) * screenspace_radius;   // screen pixels, y down

        let direction_vec = vec3f(cos_phi, sin_phi, 0.0);
        let ortho_direction_vec = direction_vec - dot(direction_vec, view_vec) * view_vec;
        let axis_vec = normalize(cross(ortho_direction_vec, view_vec));
        let projected_normal_vec = viewspace_normal - axis_vec * dot(viewspace_normal, axis_vec);
        let sign_norm = sign(dot(ortho_direction_vec, projected_normal_vec));
        var projected_normal_vec_length = length(projected_normal_vec);
        let cos_norm = clamp(dot(projected_normal_vec, view_vec) / max(projected_normal_vec_length, 1e-6), 0.0, 1.0);
        let n = sign_norm * fast_acos(cos_norm);

        let low_horizon_cos0 = cos(n + GTAO_PI_HALF);
        let low_horizon_cos1 = cos(n - GTAO_PI_HALF);
        var horizon_cos0 = low_horizon_cos0;
        var horizon_cos1 = low_horizon_cos1;

        for (var k = 0u; k < ao.steps; k = k + 1u) {
            // R1 sequence per step.
            let step_base_noise = f32(slice + k * ao.steps) * 0.6180339887498948482;
            let step_noise = fract(noise_sample + step_base_noise);
            var s = (f32(k) + step_noise) / steps_per_slice;
            s = pow(s, SAMPLE_DISTRIBUTION_POWER);
            s = s + min_s;
            // Snap to the texel (XeGTAO snaps to pixel centers too).
            let offset = vec2i(round(s * omega));
            let coord0 = clamp(pix + offset, vec2i(0), size - vec2i(1));
            let coord1 = clamp(pix - offset, vec2i(0), size - vec2i(1));
            let sample_delta0 = view_position(coord0) - pix_center_pos;
            let sample_delta1 = view_position(coord1) - pix_center_pos;
            let sample_dist0 = length(sample_delta0);
            let sample_dist1 = length(sample_delta1);
            let sample_horizon_vec0 = sample_delta0 / max(sample_dist0, 1e-6);
            let sample_horizon_vec1 = sample_delta1 / max(sample_dist1, 1e-6);
            let weight0 = clamp(sample_dist0 * falloff_mul + falloff_add, 0.0, 1.0);
            let weight1 = clamp(sample_dist1 * falloff_mul + falloff_add, 0.0, 1.0);
            var shc0 = dot(sample_horizon_vec0, view_vec);
            var shc1 = dot(sample_horizon_vec1, view_vec);
            shc0 = mix(low_horizon_cos0, shc0, weight0);
            shc1 = mix(low_horizon_cos1, shc1, weight1);
            horizon_cos0 = max(horizon_cos0, shc0);
            horizon_cos1 = max(horizon_cos1, shc1);
        }

        // XeGTAO's fudge against slight over-darkening on high slopes.
        projected_normal_vec_length = mix(projected_normal_vec_length, 1.0, 0.05);
        let h0 = -fast_acos(horizon_cos1);
        let h1 = fast_acos(horizon_cos0);
        let iarc0 = (cos_norm + 2.0 * h0 * sin(n) - cos(2.0 * h0 - n)) / 4.0;
        let iarc1 = (cos_norm + 2.0 * h1 * sin(n) - cos(2.0 * h1 - n)) / 4.0;
        visibility = visibility + projected_normal_vec_length * (iarc0 + iarc1);
    }
    visibility = visibility / slice_count;
    visibility = pow(clamp(visibility, 0.0, 1.0), FINAL_VALUE_POWER);
    visibility = max(0.03, visibility);
    textureStore(ao_out, pix, vec4f(visibility, contact, 0.0, 1.0));
}
