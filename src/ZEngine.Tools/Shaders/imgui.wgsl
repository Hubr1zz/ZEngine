// Dear ImGui draw lists: pixel-space positions, straight-alpha vertex colors, one texture per draw command.

struct Uniforms {
    // Maps ImGui display coordinates to clip space: clip = pos * scale + translate.
    scale: vec2f,
    translate: vec2f,
    // 1 for UNORM targets; 2.2 when the target is sRGB, so colors keep their look.
    gamma: f32,
}

@group(0) @binding(0) var<uniform> u: Uniforms;
@group(0) @binding(1) var tex_sampler: sampler;
@group(1) @binding(0) var tex: texture_2d<f32>;

struct VertexIn {
    @location(0) position: vec2f,
    @location(1) uv: vec2f,
    @location(2) color: vec4f,
}

struct VertexOut {
    @builtin(position) position: vec4f,
    @location(0) uv: vec2f,
    @location(1) color: vec4f,
}

@vertex
fn vs_main(v: VertexIn) -> VertexOut {
    var out: VertexOut;
    out.position = vec4f(v.position * u.scale + u.translate, 0.0, 1.0);
    out.uv = v.uv;
    out.color = v.color;
    return out;
}

@fragment
fn fs_main(v: VertexOut) -> @location(0) vec4f {
    let color = v.color * textureSample(tex, tex_sampler, v.uv);
    return vec4f(pow(color.rgb, vec3f(u.gamma)), color.a);
}
