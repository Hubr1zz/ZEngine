// GPU-driven dressing cards into the shadow maps (S5), after common.wgsl, foliage_common.wgsl and gpu_instances.wgsl:
// alpha-tested depth with the same wind as instance_card.wgsl (no dither, like shadow_foliage.wgsl). view_proj comes
// from the shadow view slot (dynamic offset 0), the draw from the draw slot (dynamic offset 1).

@group(0) @binding(0) var<uniform> view_proj: mat4x4f;
@group(0) @binding(1) var<storage, read> instances: array<DrawInstance>;
@group(0) @binding(2) var<uniform> frame: Frame;
@group(0) @binding(3) var<storage, read> materials: array<Material>;
@group(0) @binding(4) var<storage, read> visible: array<u32>;
@group(0) @binding(5) var<uniform> slot: DrawSlot;
@group(0) @binding(6) var atlas_tex: texture_2d<f32>;
@group(0) @binding(7) var material_sampler: sampler;

struct VsOut {
    @builtin(position) clip: vec4f,
    @location(0) uv: vec2f,
    @location(1) @interpolate(flat) material: u32,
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
    let world = tv.world + foliage_wind(tv.world, tv.sway, look.y, frame.wind.z * materials[material].wind, frame.time);
    out.clip = view_proj * vec4f(world, 1.0);
    out.uv = tv.uv;
    out.material = material;
    return out;
}

@fragment
fn fs_main(v: VsOut) {
    let texel = textureSample(atlas_tex, material_sampler, v.uv);
    if (texel.a < materials[v.material].alpha_cutoff) {
        discard;
    }
}
