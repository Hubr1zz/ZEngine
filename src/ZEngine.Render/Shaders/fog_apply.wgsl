// Frame step FogApply (FogApplyPass, full screen): the froxel volume over the lighting output at the pixel's distance d
// to the camera (background = froxel.far): out = surface x T_c + S_c (linear, may exceed 1: bloom and the present tone
// map follow). Reading the volume, the fog cap and the in-scatter color are in shade_fog.wgsl, shared with forward
// objects, which are drawn after this pass and fog themselves.
// Every pixel is fogged (D35), lamp shades and the background included; emissive surfaces of kind sky (material
// bit 15 + SKY_FLAG: sky panels, far openings) by sky.fog of the atmosphere profiles, without profiles not at all (D24).
// Debug views: fog = 1 - T_c, volumetric = luminance(S_c); lighting debug views pass through.
// The outline (outline.wgsl) goes on the surface before the fog goes over it.
// common.wgsl, scene_common.wgsl, shade_fog.wgsl and outline.wgsl are prepended at load time.

@group(1) @binding(0) var hdr: texture_2d<f32>;
@group(1) @binding(1) var depth: texture_depth_2d;
@group(1) @binding(2) var gbuffer_material: texture_2d<u32>;
@group(1) @binding(3) var integrated: texture_3d<f32>;
@group(1) @binding(4) var linear_sampler: sampler;
@group(2) @binding(0) var<uniform> outline: Outline;

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
    let coord = vec2i(frag.xy);
    var c = textureLoad(hdr, coord, 0);
    let is_fog_view = shadow.debug_view == 7u || shadow.debug_view == 8u;
    if (shadow.debug_view != 0u && !is_fog_view) {
        return c;
    }
    let m = textureLoad(gbuffer_material, coord, 0).a;
    let flags = materials[m & MATERIAL_INDEX_MASK].flags;
    let sky = (m & EMISSIVE_BIT) != 0u && (flags & SKY_FLAG) != 0u;
    let z = textureLoad(depth, coord, 0);
    var d = fog.far;
    if (z < 1.0) {
        d = length(world_position(frag.xy, z) - frame.camera_pos);
    }
    if (z < 1.0 && !sky) {
        if ((flags & OUTLINE_FOLIAGE_FLAG) != 0u) {
            c = vec4f(outlined(c.rgb, coord, z, d, outline.foliage), c.a);
        } else if ((flags & OUTLINE_DECOR_FLAG) != 0u) {
            c = vec4f(outlined(c.rgb, coord, z, d, outline.decor), c.a);
        } else {
            c = vec4f(outlined(c.rgb, coord, z, d, outline.building), c.a);
        }
    }
    if (fog.enabled == 0u || (sky && frame.sky_fog <= 0.0)) {
        if (is_fog_view) {
            return debug_out(vec3f(0.0));
        }
        return c;
    }
    // The volume is in the unjittered view: this (jittered) pixel shows the point at frag - jitter there.
    var f = fog_sample(integrated, linear_sampler, frag.xy - frame.jitter, d);
    if (sky) {
        f = sky_fog(f);
    }
    if (shadow.debug_view == 7u) {
        return debug_out(vec3f(1.0 - f.transmittance));
    }
    if (shadow.debug_view == 8u) {
        return debug_out(vec3f(luminance(f.inscatter)));
    }
    return vec4f(c.rgb * f.transmittance + f.inscatter, 1.0);
}
