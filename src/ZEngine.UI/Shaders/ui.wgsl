// Game UI: one instanced quad per box, shadow, glyph or picture. Positions are pixels of the target, colors straight-alpha sRGB.

struct Uniforms {
    size: vec2f,
    // 1 for UNORM targets; 2.2 when the target is sRGB, so colors keep their look.
    gamma: f32,
}

@group(0) @binding(0) var<uniform> u: Uniforms;
@group(0) @binding(1) var tex_sampler: sampler;
@group(0) @binding(2) var atlas: texture_2d<f32>;
@group(1) @binding(0) var picture: texture_2d<f32>;

const BOX = 0.0;
const GLYPH = 1.0;
const PICTURE = 2.0;

struct QuadIn {
    @location(0) rect: vec4f,    // x, y, width, height
    @location(1) uv: vec4f,      // x, y, width, height in 0..1
    @location(2) clip: vec4f,    // left, top, right, bottom
    @location(3) shape: vec4f,   // radius, border width, kind, blur (shadows)
    @location(4) color: vec4f,
    @location(5) border: vec4f,
}

struct VertexOut {
    @builtin(position) position: vec4f,
    @location(0) pixel: vec2f,
    @location(1) uv: vec2f,
    @location(2) @interpolate(flat) rect: vec4f,
    @location(3) @interpolate(flat) clip: vec4f,
    @location(4) @interpolate(flat) shape: vec4f,
    @location(5) @interpolate(flat) color: vec4f,
    @location(6) @interpolate(flat) border: vec4f,
}

@vertex
fn vs_main(@builtin(vertex_index) index: u32, q: QuadIn) -> VertexOut {
    var corners = array<vec2f, 6>(vec2f(0.0, 0.0), vec2f(1.0, 0.0), vec2f(0.0, 1.0), vec2f(0.0, 1.0), vec2f(1.0, 0.0), vec2f(1.0, 1.0));
    let corner = corners[index];
    // Shadows reach past their box.
    let grow = q.shape.w;
    let pixel = q.rect.xy - grow + corner * (q.rect.zw + 2.0 * grow);
    var out: VertexOut;
    out.position = vec4f(pixel.x / u.size.x * 2.0 - 1.0, 1.0 - pixel.y / u.size.y * 2.0, 0.0, 1.0);
    out.pixel = pixel;
    out.uv = q.uv.xy + corner * q.uv.zw;
    out.rect = q.rect;
    out.clip = q.clip;
    out.shape = q.shape;
    out.color = q.color;
    out.border = q.border;
    return out;
}

// Signed distance to a box with round corners, negative inside.
fn box_distance(point: vec2f, half_size: vec2f, radius: f32) -> f32 {
    let q = abs(point) - half_size + radius;
    return length(max(q, vec2f(0.0))) + min(max(q.x, q.y), 0.0) - radius;
}

@fragment
fn fs_main(v: VertexOut) -> @location(0) vec4f {
    // Both textures are sampled before any branch (derivatives).
    let glyph = textureSample(atlas, tex_sampler, v.uv).r;
    let sampled = textureSample(picture, tex_sampler, v.uv);
    if (v.pixel.x < v.clip.x || v.pixel.y < v.clip.y || v.pixel.x > v.clip.z || v.pixel.y > v.clip.w) {
        discard;
    }
    var color = v.color;
    if (v.shape.z == GLYPH) {
        color.a *= glyph;
        return vec4f(pow(color.rgb, vec3f(u.gamma)), color.a);
    }
    if (v.shape.z == PICTURE) {
        color *= sampled;
    }
    let half_size = v.rect.zw * 0.5;
    let distance = box_distance(v.pixel - v.rect.xy - half_size, half_size, min(v.shape.x, min(half_size.x, half_size.y)));
    if (v.shape.w > 0.0) {
        let fade = 1.0 - smoothstep(-v.shape.w, v.shape.w, distance);
        return vec4f(pow(color.rgb, vec3f(u.gamma)), color.a * fade * fade);
    }
    if (v.shape.y > 0.0) {
        // The border lies inside the box.
        let edge = clamp(distance + v.shape.y + 0.5, 0.0, 1.0) * v.border.a;
        let alpha = edge + color.a * (1.0 - edge);
        color = vec4f((v.border.rgb * edge + color.rgb * color.a * (1.0 - edge)) / max(alpha, 0.0001), alpha);
    }
    color.a *= clamp(0.5 - distance, 0.0, 1.0);
    return vec4f(pow(color.rgb, vec3f(u.gamma)), color.a);
}
