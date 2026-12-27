// S5 grass blades into the G-buffer, after common.wgsl, foliage_common.wgsl, gpu_instances.wgsl, grass_common.wgsl.
// Geometric blades (a 4-segment strip tapering to the tip), no alpha texture: the main draw writes without discard; the
// alt draw holds the blades in the thinning fade band and dithers them out (TAA resolves the dither). Survivors of the
// distance thinning widen by 1/sqrt(keep) so the meadow keeps its coverage. Wind (foliage_wind at the root, weight s^2)
// and the interaction window bend the blade; the previous frame's wind time and window give the motion vector.

@group(0) @binding(0) var<uniform> frame: Frame;
@group(0) @binding(1) var<storage, read> instances: array<DrawInstance>;
@group(0) @binding(2) var<storage, read> materials: array<Material>;
@group(0) @binding(3) var<storage, read> visible: array<u32>;
@group(0) @binding(4) var<uniform> slot: DrawSlot;

@group(1) @binding(0) var<uniform> grass: GrassUniforms;
@group(1) @binding(1) var displacement_now: texture_2d<f32>;
@group(1) @binding(2) var displacement_prev: texture_2d<f32>;
@group(1) @binding(3) var window_sampler: sampler;

struct VsOut {
    @builtin(position) clip: vec4f,
    @location(0) normal: vec3f,
    @location(1) shade: vec2f,                         // albedo scale, ao
    @location(2) @interpolate(flat) material: vec2u,   // material index, dryness 0..255
    @location(3) @interpolate(flat) fade: f32,         // alt draw: coverage left in the fade band
    @location(4) clip_now: vec4f,
    @location(5) clip_prev: vec4f,
    @location(6) world: vec3f,
}

struct GBufferOut {
    @location(0) material: vec4u,
    @location(1) albedo: vec4f,
    @location(2) normal: vec4f,
    @location(3) motion: vec2f,
}

fn window_sample(tex: texture_2d<f32>, origin: vec2f, xz: vec2f) -> vec3f {
    if (grass.interaction == 0u) {
        return vec3f(0.0);
    }
    let extent = grass.texel * f32(textureDimensions(tex).x);
    let uv = (xz - origin) / extent;
    if (any(uv < vec2f(0.0)) || any(uv > vec2f(1.0))) {
        return vec3f(0.0);
    }
    return textureSampleLevel(tex, window_sampler, uv, 0.0).xyz;
}

// Blade centre line at s (0 root .. 1 tip) under displacement d (push x, push z, flatten) and wind at time t.
fn blade_point(inst: DrawInstance, facing: vec3f, s: f32, d: vec3f, strength: f32, phase: f32, t: f32) -> vec3f {
    let h = inst.height;
    let lift = h * s * (1.0 - d.z * s);
    let lean = facing * (inst.bend * h * s * s);
    let push = vec3f(d.x, 0.0, d.y) * (s * s);
    return inst.pos + vec3f(0.0, lift, 0.0) + lean + push + foliage_wind(inst.pos, s * s, phase, strength, t);
}

@vertex
fn vs_main(@builtin(vertex_index) vertex_index: u32, @builtin(instance_index) instance_index: u32) -> VsOut {
    var out: VsOut;
    let batched = batch_vertex(instance_index, vertex_index, slot.segments);
    let index = visible[slot.visible_base + batched.x];
    if (index == NO_INSTANCE) {
        out.clip = vec4f(0.0, 0.0, 0.0, 1.0);
        return out;
    }
    let inst = instances[index];
    let material = instance_material(inst);
    let level = batched.y / 2u;
    let side = batched.y % 2u;
    let s = f32(level) / f32(slot.segments);
    let facing = oct_decode(inst.facing);
    let right = normalize(cross(vec3f(0.0, 1.0, 0.0), facing));
    let keep = grass_keep(distance(inst.pos, frame.camera_pos), grass.thin_start, grass.max_distance);
    let widen = clamp(inverseSqrt(max(keep, 0.16)), 1.0, 2.5);
    let half_width = 0.5 * inst.width * widen * (1.0 - 0.92 * pow(s, 1.5));
    let offset = right * select(-half_width, half_width, side == 1u);
    let look = unpack2x16unorm(inst.look);
    let strength = frame.wind.z * materials[material].wind;
    let d_now = window_sample(displacement_now, grass.window_origin, inst.pos.xz);
    let d_prev = window_sample(displacement_prev, grass.window_prev, inst.pos.xz);
    let world = blade_point(inst, facing, s, d_now, strength, look.y, frame.time) + offset;
    let world_prev = blade_point(inst, facing, s, d_prev, strength, look.y, frame.prev_time) + offset;
    out.clip = frame.view_proj * vec4f(world, 1.0);
    // Two-sided: the shading normal leans toward the viewer's side of the blade, mostly up (soft meadow lighting).
    let toward = facing * select(-1.0, 1.0, dot(facing, frame.camera_pos - inst.pos) >= 0.0);
    out.normal = normalize(vec3f(0.0, 1.0, 0.0) * 0.6 + toward * 0.4);
    out.shade = vec2f(look.x * 2.0 * (0.7 + 0.4 * s), 0.5 + 0.5 * s);
    out.material = vec2u(material, inst.extra);
    out.fade = clamp((keep - seed_unit(inst.seed)) / max(grass.fade_width, 1e-4), 0.0, 1.0);
    out.clip_now = frame.view_proj_nojitter * vec4f(world, 1.0);
    out.clip_prev = frame.prev_view_proj * vec4f(world_prev, 1.0);
    out.world = world;
    return out;
}

fn clip_uv(clip: vec4f) -> vec2f {
    let ndc = clip.xy / clip.w;
    return vec2f(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
}

fn gbuffer(v: VsOut) -> GBufferOut {
    let mat = materials[v.material.x];
    let side = foliage_side(v.world);
    var out: GBufferOut;
    let weight = u32(round(clamp(mat.secondary_weight * f32(v.material.y) / 255.0, 0.0, 1.0) * 255.0));
    out.material = vec4u(mat.palette_row, mat.secondary_row, weight, v.material.x & MATERIAL_INDEX_MASK);
    if (mat.transmission > 0.0) {
        out.material = out.material | vec4u(brush_axis_pack(side), 0u, 0u);
    }
    out.albedo = vec4f(vec3f(v.shade.x), 1.0);
    out.normal = vec4f(normalize(v.normal), v.shade.y);
    out.motion = vec2f(4.0);
    if (v.clip_prev.w > 1e-6) {
        out.motion = clip_uv(v.clip_now) - clip_uv(v.clip_prev);
    }
    return out;
}

@fragment
fn fs_main(v: VsOut) -> GBufferOut {
    return gbuffer(v);
}

@fragment
fn fs_fade(v: VsOut) -> GBufferOut {
    if (foliage_noise(v.clip.xy) >= v.fade) {
        discard;
    }
    return gbuffer(v);
}
