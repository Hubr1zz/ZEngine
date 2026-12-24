// Geometry pass, dressing foliage (DressingFile): alpha-tested cards with wind. Same G-buffer outputs as geometry.wgsl.
// Atlas (linear): R = luminance, G = secondary-row mask (stems, roots, dry leaves), A = coverage. The alpha cutoff is
// dithered by the per-frame noise so TAA converges soft edges. Normals come bent from the mesh and are used for both
// sides (no flip). Motion vectors include the wind displacement of the previous frame (frame.prev_time).

@group(0) @binding(0) var<uniform> frame: Frame;
@group(0) @binding(1) var<storage, read> instances: array<Instance>;
@group(0) @binding(2) var<storage, read> materials: array<Material>;

@group(1) @binding(0) var atlas_tex: texture_2d<f32>;
@group(1) @binding(1) var unused_normal_tex: texture_2d<f32>;
@group(1) @binding(2) var unused_occlusion_tex: texture_2d<f32>;
@group(1) @binding(3) var material_sampler: sampler;

struct VsIn {
    @location(0) position: vec3f,
    @location(1) normal: vec3f,
    @location(2) uv: vec2f,
    @location(3) tangent: vec4f,
    @location(4) color: vec3f,
    @builtin(instance_index) instance: u32,
}

struct VsOut {
    @builtin(position) clip: vec4f,
    @location(0) normal: vec3f,
    @location(1) uv: vec2f,
    @location(2) color: vec3f,
    @location(3) @interpolate(flat) instance: u32,
    @location(4) clip_now: vec4f,
    @location(5) clip_prev: vec4f,
}

@vertex
fn vs_main(v: VsIn) -> VsOut {
    let inst = instances[v.instance];
    let mat = materials[inst.material];
    let base = instance_point(inst, v.position);
    let strength = frame.wind.z * mat.wind;
    let world = base + foliage_wind(base, v.color.r, v.color.g, strength, frame.time);
    let world_prev = base + foliage_wind(base, v.color.r, v.color.g, strength, frame.prev_time);
    var out: VsOut;
    out.clip = frame.view_proj * vec4f(world, 1.0);
    out.normal = instance_normal(inst, v.normal);
    out.uv = v.uv;
    out.color = v.color;
    out.instance = v.instance;
    out.clip_now = frame.view_proj_nojitter * vec4f(world, 1.0);
    out.clip_prev = frame.prev_view_proj * vec4f(world_prev, 1.0);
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

@fragment
fn fs_main(v: VsOut) -> GBufferOut {
    let inst = instances[v.instance];
    let mat = materials[inst.material];
    let texel = textureSample(atlas_tex, material_sampler, v.uv);
    let cutoff = mat.alpha_cutoff + (foliage_noise(v.clip.xy) - 0.5) * 0.3;
    if (texel.a < cutoff) {
        discard;
    }
    var out: GBufferOut;
    let weight = u32(round(clamp(mat.secondary_weight * texel.g, 0.0, 1.0) * 255.0));
    out.material = vec4u(mat.palette_row, mat.secondary_row, weight, inst.material & MATERIAL_INDEX_MASK);
    out.albedo = vec4f(vec3f(texel.r * v.color.b * 2.0), 1.0);
    // AO: anchors (sway weight 0) sit in the dark of the wall or clump, tips are open.
    let ao = 0.72 + 0.28 * sqrt(clamp(v.color.r, 0.0, 1.0));
    out.normal = vec4f(normalize(v.normal), ao);
    out.motion = vec2f(4.0);
    if (v.clip_prev.w > 1e-6) {
        out.motion = clip_uv(v.clip_now) - clip_uv(v.clip_prev);
    }
    return out;
}
