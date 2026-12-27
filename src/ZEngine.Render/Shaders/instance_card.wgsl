// GPU-driven dressing cards (S5): flat, card and hang instances drawn indirectly from the cull's visible lists; after
// common.wgsl, foliage_common.wgsl and gpu_instances.wgsl. Same look as the old baked path (geometry_foliage.wgsl).
// P0 alpha strategy: fs_depth is the depth prepass (dithered alpha test, no color); fs_gbuffer then runs with depth
// compare Equal and no discard, so the G-buffer is written once per pixel. fs_gbuffer_tested is the single-pass variant
// (gpu_driven.prepass = 0). The clip position is @invariant so both passes produce identical depth.
// Atlas (linear): R = luminance, G = secondary-row mask, A = coverage.

@group(0) @binding(0) var<uniform> frame: Frame;
@group(0) @binding(1) var<storage, read> instances: array<DrawInstance>;
@group(0) @binding(2) var<storage, read> materials: array<Material>;
@group(0) @binding(3) var<storage, read> visible: array<u32>;
@group(0) @binding(4) var<uniform> slot: DrawSlot;

@group(1) @binding(0) var atlas_tex: texture_2d<f32>;
@group(1) @binding(1) var material_sampler: sampler;

struct VsOut {
    @builtin(position) @invariant clip: vec4f,
    @location(0) normal: vec3f,
    @location(1) uv: vec2f,
    @location(2) color: vec3f,     // sway weight, phase, luminance x 0.5 (the old vertex color)
    @location(3) @interpolate(flat) material: u32,
    @location(4) clip_now: vec4f,
    @location(5) clip_prev: vec4f,
    @location(6) world: vec3f,
}

@vertex
fn vs_main(@builtin(vertex_index) vertex_index: u32, @builtin(instance_index) instance_index: u32) -> VsOut {
    var out: VsOut;
    let batched = batch_vertex(instance_index, vertex_index, slot.segments);
    let index = visible[slot.visible_base + batched.x];
    if (index == NO_INSTANCE) {
        // Padding of the last batch: every vertex of the strip lands on one point, no triangle is rasterized.
        out.clip = vec4f(0.0, 0.0, 0.0, 1.0);
        return out;
    }
    let inst = instances[index];
    let material = instance_material(inst);
    let tv = card_vertex(inst, batched.y, slot.segments);
    let look = unpack2x16unorm(inst.look);
    let strength = frame.wind.z * materials[material].wind;
    let world = tv.world + foliage_wind(tv.world, tv.sway, look.y, strength, frame.time);
    let world_prev = tv.world + foliage_wind(tv.world, tv.sway, look.y, strength, frame.prev_time);
    out.clip = frame.view_proj * vec4f(world, 1.0);
    out.normal = oct_decode(inst.shade);
    out.uv = tv.uv;
    out.color = vec3f(tv.sway, look.y, look.x);
    out.material = material;
    out.clip_now = frame.view_proj_nojitter * vec4f(world, 1.0);
    out.clip_prev = frame.prev_view_proj * vec4f(world_prev, 1.0);
    out.world = world;
    return out;
}

struct GBufferOut {
    @location(0) material: vec4u,
    @location(1) albedo: vec4f,
    @location(2) normal: vec4f,
    @location(3) motion: vec2f,
}

fn clip_uv(clip: vec4f) -> vec2f {
    let ndc = clip.xy / clip.w;
    return vec2f(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
}

fn covered(v: VsOut) -> bool {
    let texel = textureSample(atlas_tex, material_sampler, v.uv);
    let cutoff = materials[v.material].alpha_cutoff + (foliage_noise(v.clip.xy) - 0.5) * 0.3;
    return texel.a >= cutoff;
}

fn gbuffer(v: VsOut) -> GBufferOut {
    let mat = materials[v.material];
    let texel = textureSample(atlas_tex, material_sampler, v.uv);
    let side = foliage_side(v.world);
    var out: GBufferOut;
    let weight = u32(round(clamp(mat.secondary_weight * texel.g, 0.0, 1.0) * 255.0));
    out.material = vec4u(mat.palette_row, mat.secondary_row, weight, v.material & MATERIAL_INDEX_MASK);
    out.albedo = vec4f(vec3f(texel.r * v.color.b * 2.0), 1.0);
    if (mat.transmission > 0.0) {
        out.material = out.material | vec4u(brush_axis_pack(side), 0u, 0u);
        out.albedo.a = 1.0 - texel.g;   // stems and roots let no light through
    }
    let ao = 0.72 + 0.28 * sqrt(clamp(v.color.r, 0.0, 1.0));
    out.normal = vec4f(normalize(v.normal), ao);
    out.motion = vec2f(4.0);
    if (v.clip_prev.w > 1e-6) {
        out.motion = clip_uv(v.clip_now) - clip_uv(v.clip_prev);
    }
    return out;
}

@fragment
fn fs_depth(v: VsOut) {
    if (!covered(v)) {
        discard;
    }
}

@fragment
fn fs_gbuffer(v: VsOut) -> GBufferOut {
    return gbuffer(v);
}

@fragment
fn fs_gbuffer_tested(v: VsOut) -> GBufferOut {
    if (!covered(v)) {
        discard;
    }
    return gbuffer(v);
}
