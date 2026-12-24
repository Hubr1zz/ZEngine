// Shadow pass, dressing foliage: alpha-tested depth with the same wind as geometry_foliage.wgsl (cards cast dappled
// shadows, also into the froxel light shafts). view_proj comes from the 256-byte slot selected by dynamic offset.

@group(0) @binding(0) var<uniform> view_proj: mat4x4f;
@group(0) @binding(1) var<storage, read> instances: array<Instance>;
@group(0) @binding(2) var<uniform> frame: Frame;
@group(0) @binding(3) var<storage, read> materials: array<Material>;
@group(0) @binding(4) var atlas_tex: texture_2d<f32>;
@group(0) @binding(5) var material_sampler: sampler;

struct VsOut {
    @builtin(position) clip: vec4f,
    @location(0) uv: vec2f,
    @location(1) @interpolate(flat) instance: u32,
}

@vertex
fn vs_main(@location(0) position: vec3f, @location(2) uv: vec2f, @location(4) color: vec3f, @builtin(instance_index) instance: u32) -> VsOut {
    let inst = instances[instance];
    let base = instance_point(inst, position);
    let world = base + foliage_wind(base, color.r, color.g, frame.wind.z * materials[inst.material].wind, frame.time);
    var out: VsOut;
    out.clip = view_proj * vec4f(world, 1.0);
    out.uv = uv;
    out.instance = instance;
    return out;
}

@fragment
fn fs_main(v: VsOut) {
    let texel = textureSample(atlas_tex, material_sampler, v.uv);
    if (texel.a < materials[instances[v.instance].material].alpha_cutoff) {
        discard;
    }
}
