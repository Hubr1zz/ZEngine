// Ground grid of the editor viewport: lines on the plane y = 0, hidden by what stands in front, fading with distance.

struct Uniforms {
    view_proj: mat4x4f,
    inverse: mat4x4f,
    camera: vec4f,
    line_color: vec4f,
    axis_x: vec4f,
    axis_z: vec4f,
    // x: spacing of the fine lines, y: of the strong ones, z: distance at which everything is gone
    spacing: vec4f,
}

@group(0) @binding(0) var<uniform> u: Uniforms;
@group(0) @binding(1) var depth: texture_depth_2d;

@vertex
fn vs_main(@builtin(vertex_index) index: u32) -> @builtin(position) vec4f {
    let corner = vec2f(f32((index << 1u) & 2u), f32(index & 2u));
    return vec4f(corner * 2.0 - 1.0, 0.0, 1.0);
}

// How much of the pixel a line about a pixel wide covers; none where the lines would run together.
fn lines(at: vec2f, spacing: f32, width: vec2f) -> f32 {
    let cell = width / spacing;
    let distance = abs(fract(at / spacing - 0.5) - 0.5) / max(cell, vec2f(1e-6));
    let cover = (1.0 - clamp(distance, vec2f(0.0), vec2f(1.0))) * (1.0 - smoothstep(vec2f(0.15), vec2f(0.4), cell));
    return max(cover.x, cover.y);
}

@fragment
fn fs_main(@builtin(position) position: vec4f) -> @location(0) vec4f {
    let size = vec2f(textureDimensions(depth));
    let ndc = vec2f(position.x / size.x * 2.0 - 1.0, 1.0 - position.y / size.y * 2.0);
    let near = u.inverse * vec4f(ndc, 0.0, 1.0);
    let ray = near.xyz / near.w - u.camera.xyz;
    let t = -u.camera.y / ray.y;
    let at = u.camera.xyz + ray * t;
    let width = fwidth(at.xz);
    let away = distance(at, u.camera.xyz);
    if (t <= 0.0 || away > u.spacing.z) {
        discard;
    }
    let clip = u.view_proj * vec4f(at, 1.0);
    // A floor at height 0 shows the lines too: the plane is moved a little towards the camera.
    let plane = u.view_proj * vec4f(mix(at, u.camera.xyz, 0.002), 1.0);
    if (clip.w <= 0.0 || plane.z / plane.w > textureLoad(depth, vec2i(position.xy), 0)) {
        discard;
    }
    let fade = 1.0 - smoothstep(u.spacing.z * 0.3, u.spacing.z, away);
    var color = u.line_color;
    var cover = max(lines(at.xz, u.spacing.x, width) * 0.35, lines(at.xz, u.spacing.y, width));
    let axes = 1.0 - clamp(abs(at.zx) / max(width.yx * 1.5, vec2f(1e-6)), vec2f(0.0), vec2f(1.0));
    if (axes.x > cover) {
        color = u.axis_x;
        cover = axes.x;
    }
    if (axes.y > cover) {
        color = u.axis_z;
        cover = axes.y;
    }
    return vec4f(color.rgb, color.a * cover * fade);
}
