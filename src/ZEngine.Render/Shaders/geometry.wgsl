// Geometry pass, after mesh_lod.wgsl: writes the G-buffer. Output locations follow GBufferLayout (C#) order:
// 0 gbuffer.material, 1 gbuffer.albedo, 2 gbuffer.normal, 3 gbuffer.motion (gbuffer.decal belongs to the decal pass).
// Dressing foliage uses geometry_foliage.wgsl.
// The raster uses the (TAA-jittered) frame.view_proj; motion = uv_now - uv_prev from the unjittered current and previous
// view-projections. A static slot has the same model matrix in both frames; a moving one (slot_flags >> SLOT_DYNAMIC_SHIFT
// = its index + 1) takes the previous frame's from `previous`. CPU mirror: MeshMotionMath, GpuMeshMotion.
// Mesh draws are indirect: the instance's slot comes from the visible list bound as an instance-step vertex buffer
// (location 6), not from instance_index.
// gbuffer.material g/b = secondary row and weight after the layer 2 material mask (weathering.wgsl); the high bytes of
// rgb hold the pen strokes of materials with hatch = 1 (hatch_pattern).
// fs_main is for meshes with one level of detail; fs_fade shares the pixels between two levels around a switch (lod.fade);
// fs_level is debug.view = lod.
// Group 1 is the per-material bind group (glTF baseColor / normal / occlusion textures; 1x1 defaults when absent).

@group(0) @binding(0) var<uniform> frame: Frame;
@group(0) @binding(1) var<storage, read> instances: array<Instance>;
@group(0) @binding(2) var<storage, read> materials: array<Material>;
@group(0) @binding(3) var<uniform> weathering: Weathering;
@group(0) @binding(4) var moisture_tex: texture_3d<f32>;
@group(0) @binding(5) var moisture_sampler: sampler;
@group(0) @binding(6) var<storage, read> slot_flags: array<u32>;          // MeshDrawResources.FlagBuffer
@group(0) @binding(7) var<storage, read> previous: array<InstanceMotion>; // one per moving instance
@group(0) @binding(8) var<uniform> moisture: Moisture;
@group(0) @binding(9) var<uniform> hatch: Hatch;
@group(0) @binding(10) var hatch_tile: texture_2d<f32>;       // hatch_bake.wgsl
@group(0) @binding(11) var hatch_middles: texture_2d<f32>;
// binding 12: lod (mesh_lod.wgsl)
@group(0) @binding(13) var<storage, read> slot_bounds: array<vec4f>;      // MeshDrawResources.BoundsBuffer

// The rows of a moving instance's transform in the previous frame (GpuMeshMotion, 48 bytes).
struct InstanceMotion {
    row0: vec4f,
    row1: vec4f,
    row2: vec4f,
}

const SLOT_DYNAMIC_SHIFT: u32 = 8u;

fn motion_point(m: InstanceMotion, p: vec3f) -> vec3f {
    let h = vec4f(p, 1.0);
    return vec3f(dot(m.row0, h), dot(m.row1, h), dot(m.row2, h));
}

@group(1) @binding(0) var base_color_tex: texture_2d<f32>;   // sRGB view: sampled values are linear
@group(1) @binding(1) var normal_tex: texture_2d<f32>;       // tangent-space normal, linear
@group(1) @binding(2) var occlusion_tex: texture_2d<f32>;    // AO in R (also for packed ORM images)
@group(1) @binding(3) var material_sampler: sampler;         // linear, repeat, anisotropy 8

struct VsIn {
    @location(0) position: vec3f,
    @location(1) normal: vec3f,
    @location(2) uv: vec2f,
    @location(3) tangent: vec4f,
    @location(4) color: vec3f,
    @location(5) cavity: f32,          // glTF _CAVITY (layer 2 grime only)
    @location(6) slot: u32,            // mesh instance slot (MeshDrawResources visible list)
}

struct VsOut {
    @builtin(position) clip: vec4f,
    @location(0) normal: vec3f,
    @location(1) tangent: vec4f,
    @location(2) uv: vec2f,
    @location(3) color: vec3f,
    @location(4) @interpolate(flat) instance: u32,
    @location(5) clip_now: vec4f,      // unjittered current clip position
    @location(6) clip_prev: vec4f,     // unjittered previous-frame clip position
    @location(7) world: vec3f,
    @location(8) cavity: f32,
    @location(9) @interpolate(flat) mirrored: u32,   // 1 = instance_mirrored: front_facing is the wrong way round
}

@vertex
fn vs_main(v: VsIn) -> VsOut {
    let inst = instances[v.slot];
    let world = vec4f(instance_point(inst, v.position), 1.0);
    var out: VsOut;
    out.clip = frame.view_proj * world;
    out.normal = instance_normal(inst, v.normal);
    // Mirroring also turns the handedness of the tangent frame around.
    let mirrored = instance_mirrored(inst);
    out.tangent = vec4f(instance_vector(inst, v.tangent.xyz), select(v.tangent.w, -v.tangent.w, mirrored));
    out.uv = v.uv;
    out.cavity = v.cavity;
    out.color = v.color * inst.base_color;
    out.instance = v.slot;
    out.mirrored = u32(mirrored);
    out.clip_now = frame.view_proj_nojitter * world;
    var world_prev = world;
    let dynamic = slot_flags[v.slot] >> SLOT_DYNAMIC_SHIFT;
    if (dynamic != 0u) {
        world_prev = vec4f(motion_point(previous[dynamic - 1u], v.position), 1.0);
    }
    out.clip_prev = frame.prev_view_proj * world_prev;
    out.world = world.xyz;
    return out;
}

struct GBufferOut {
    @location(0) material: vec4u,
    @location(1) albedo: vec4f,
    @location(2) normal: vec4f,
    @location(3) motion: vec2f,
}

// Screen uv (0..1, y down) of a clip position.
fn clip_uv(clip: vec4f) -> vec2f {
    let ndc = clip.xy / clip.w;
    return vec2f(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
}

fn surface(v: VsOut, front: bool) -> GBufferOut {
    let inst = instances[v.instance];
    let mat = materials[inst.material];
    let base = textureSample(base_color_tex, material_sampler, v.uv);
    let normal_sample = textureSample(normal_tex, material_sampler, v.uv).xyz;
    let occlusion_sample = textureSample(occlusion_tex, material_sampler, v.uv).r;
    let uv_dx = dpdx(v.uv);
    let uv_dy = dpdy(v.uv);
    let world_dx = dpdx(v.world);
    let world_dy = dpdy(v.world);

    // TBN from the interpolated vertex frame (Gram-Schmidt), bitangent handedness from tangent.w.
    let n = normalize(v.normal);
    var t = v.tangent.xyz - n * dot(n, v.tangent.xyz);
    if (dot(t, t) < 1e-12) {
        t = select(vec3f(1.0, 0.0, 0.0), vec3f(0.0, 1.0, 0.0), abs(n.x) > 0.9);
        t = t - n * dot(n, t);
    }
    t = normalize(t);
    let b = cross(n, t) * select(1.0, -1.0, v.tangent.w < 0.0);
    var tangent_normal = normal_sample * 2.0 - 1.0;
    tangent_normal = vec3f(tangent_normal.xy * mat.normal_scale, tangent_normal.z);
    var shading_normal = normalize(t * tangent_normal.x + b * tangent_normal.y + n * tangent_normal.z);
    if (front == (v.mirrored != 0u)) {
        shading_normal = -shading_normal; // two-sided surfaces: light the side facing the camera
    }
    let ao = 1.0 + mat.occlusion_strength * (occlusion_sample - 1.0);

    var flags = inst.material & MATERIAL_INDEX_MASK;
    if (mat.emissive != 0u) {
        flags = flags | EMISSIVE_BIT;
    }
    var out: GBufferOut;
    let secondary = weather_secondary(weathering, moisture, moisture_tex, moisture_sampler, v.world, shading_normal, mat.weather, v.cavity, occlusion_sample, mat.secondary_row, mat.secondary_weight);
    let weight = u32(round(clamp(secondary.y, 0.0, 1.0) * 255.0));
    out.material = vec4u(mat.palette_row, u32(secondary.x), weight, flags);
    if ((mat.flags & HATCH_FLAG) != 0u) {
        // The lines run along the second coordinate.
        let along_u = (mat.flags & HATCH_ALONG_U_FLAG) != 0u;
        out.material = out.material | vec4u(hatch_pattern(select(v.uv, v.uv.yx, along_u), select(uv_dx, uv_dx.yx, along_u), select(uv_dy, uv_dy.yx, along_u), v.world, world_dx, world_dy, n, vec2i(v.clip.xy)), 0u);
    }
    if (mat.brush_light > 0.0) {
        out.material = vec4u((out.material.rg & vec2u(0xFFu)) | brush_axis_pack(t), out.material.ba);
    }
    // rgb = baseColorFactor x vertex color x texture; a = per-pixel t mask (1 until there is a t texture), the lighting
    // pass multiplies it by the material t. Materials with brush_light keep their brush relief there (lit has no t), those
    // with transmission how thin the pixel is.
    out.albedo = vec4f(v.color * base.rgb, select(1.0, base.a, mat.brush_light > 0.0 || mat.transmission > 0.0));
    if (mat.emissive != 0u && mat.has_emissive_color != 0u) {
        out.albedo = vec4f(mat.emissive_color, 1.0);
    }
    out.normal = vec4f(shading_normal, ao);                // w = AO (occlusion texture, strength applied)
    // TAA: history uv = uv - motion; a point behind the previous camera gets a motion that leaves the screen (no history).
    out.motion = vec2f(4.0);
    if (v.clip_prev.w > 1e-6) {
        out.motion = clip_uv(v.clip_now) - clip_uv(v.clip_prev);
    }
    return out;
}

@fragment
fn fs_main(v: VsOut, @builtin(front_facing) front: bool) -> GBufferOut {
    return surface(v, front);
}

// The noise moves with the TAA frame, which makes the shared pixels a blend.
@fragment
fn fs_fade(v: VsOut, @builtin(front_facing) front: bool) -> GBufferOut {
    let out = surface(v, front);
    let pixels = lod_pixels(slot_flags[v.instance], slot_bounds[v.instance]);
    let noise = foliage_noise(v.clip.xy);
    if (noise < pixels.x || noise >= pixels.y) {
        discard;
    }
    return out;
}

@fragment
fn fs_level(v: VsOut, @builtin(front_facing) front: bool) -> GBufferOut {
    var out = surface(v, front);
    let flags = slot_flags[v.instance];
    let pixels = lod_pixels(flags, slot_bounds[v.instance]);
    let noise = foliage_noise(v.clip.xy);
    if (noise < pixels.x || noise >= pixels.y) {
        discard;
    }
    var colors = array<vec3f, 4>(vec3f(0.1, 0.6, 0.15), vec3f(0.85, 0.75, 0.1), vec3f(0.95, 0.4, 0.05), vec3f(0.8, 0.05, 0.05));
    out.albedo = vec4f(select(vec3f(0.3), colors[slot_level(flags)], slot_last_level(flags) > 0u), 1.0);
    return out;
}
