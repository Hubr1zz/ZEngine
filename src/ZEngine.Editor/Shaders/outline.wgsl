// Selection outline of the editor viewport: selected meshes as a mask (seen through walls), then its edge over the picture.

struct Uniforms {
    view_proj: mat4x4f,
    selected: vec4f,
    active_one: vec4f,
    radius: f32,
    pad0: f32,
    pad1: f32,
    pad2: f32,
}

struct Item {
    model: mat4x4f,
    value: vec4f,
}

@group(0) @binding(0) var<uniform> u: Uniforms;
@group(0) @binding(1) var<storage, read> items: array<Item>;
@group(1) @binding(0) var mask: texture_2d<f32>;

struct MaskOut {
    @builtin(position) position: vec4f,
    @location(0) @interpolate(flat) value: f32,
}

@vertex
fn vs_mask(@location(0) position: vec3f, @builtin(instance_index) index: u32) -> MaskOut {
    var out: MaskOut;
    out.position = u.view_proj * items[index].model * vec4f(position, 1.0);
    out.value = items[index].value.x;
    return out;
}

@fragment
fn fs_mask(in: MaskOut) -> @location(0) vec4f {
    return vec4f(in.value, 0.0, 0.0, 1.0);
}

@vertex
fn vs_edge(@builtin(vertex_index) index: u32) -> @builtin(position) vec4f {
    let corner = vec2f(f32((index << 1u) & 2u), f32(index & 2u));
    return vec4f(corner * 2.0 - 1.0, 0.0, 1.0);
}

@fragment
fn fs_edge(@builtin(position) position: vec4f) -> @location(0) vec4f {
    let size = vec2i(textureDimensions(mask));
    let center = vec2i(position.xy);
    if (textureLoad(mask, center, 0).r > 0.0) {
        discard;
    }
    let reach = i32(ceil(u.radius));
    var nearest = 1e6;
    var value = 0.0;
    for (var y = -reach; y <= reach; y++) {
        for (var x = -reach; x <= reach; x++) {
            let at = center + vec2i(x, y);
            if (any(at < vec2i(0)) || any(at >= size)) {
                continue;
            }
            let m = textureLoad(mask, at, 0).r;
            if (m > 0.0) {
                nearest = min(nearest, length(vec2f(f32(x), f32(y))));
                value = max(value, m);
            }
        }
    }
    let alpha = clamp(u.radius + 0.5 - nearest, 0.0, 1.0);
    if (alpha <= 0.0) {
        discard;
    }
    let color = select(u.selected, u.active_one, value > 0.75);
    return vec4f(color.rgb, alpha * color.a);
}
