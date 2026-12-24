// D23 particle draw (ParticlePass, after FogApply, before Taa): one quad (6 vertices) per pool slot, additive into
// hdr.fog, no sorting, no depth attachment. Dead or unlit slots collapse to a clipped point. The quad is a
// velocity-stretched streak (head at the particle, tail behind it) or a camera-facing sprite. Narrower than
// SHAPE_MIN_PX pixels it is widened and dimmed by the same factor (energy kept), so sub-pixel drips neither vanish nor
// alias. Soft depth: the scene depth fades the particle out within SHAPE_SOFT_DEPTH meters in front of a surface and
// hides it behind. Alpha adds the TAA reactive weight (SHAPE_REACTIVE x coverage): taa_resolve trusts the current frame
// there, so fast thin streaks are not smeared into the history (fog apply writes alpha 1; reactive = alpha - 1).
// common.wgsl (Frame), particle_struct.wgsl and the type's generated shape constants are prepended at load time.

@group(0) @binding(0) var<uniform> frame: Frame;
@group(0) @binding(1) var<storage, read> particles: array<Particle>;
@group(0) @binding(2) var scene_depth: texture_depth_2d;

struct VsOut {
    @builtin(position) position: vec4f,
    @location(0) uv: vec2f,
    @location(1) color: vec3f,
    @location(2) dist: f32,
}

// Pixels between the projections of a and b (both in front of the camera).
fn pixel_distance(a: vec3f, b: vec3f) -> f32 {
    let ca = frame.view_proj * vec4f(a, 1.0);
    let cb = frame.view_proj * vec4f(b, 1.0);
    let d = (ca.xy / max(ca.w, 1e-5) - cb.xy / max(cb.w, 1e-5)) * 0.5 * frame.viewport;
    return length(d);
}

@vertex
fn vs_main(@builtin(vertex_index) vertex: u32, @builtin(instance_index) instance: u32) -> VsOut {
    var out: VsOut;
    out.position = vec4f(0.0, 0.0, 2.0, 1.0);
    out.uv = vec2f(0.0);
    out.color = vec3f(0.0);
    out.dist = 0.0;
    let p = particles[instance];
    if (p.life <= 0.0 || max(p.color.r, max(p.color.g, p.color.b)) <= 0.0) {
        return out;
    }
    let to_camera = frame.camera_pos - p.pos;
    let dist = length(to_camera);
    if (dist < 0.05) {
        return out;
    }
    let view = to_camera / dist;
    // Corners: u across (-1..1), v along (0 = tail, 1 = head) for streaks, -1..1 for sprites.
    var corners = array<vec2f, 6>(vec2f(-1.0, 0.0), vec2f(1.0, 0.0), vec2f(1.0, 1.0), vec2f(-1.0, 0.0), vec2f(1.0, 1.0), vec2f(-1.0, 1.0));
    let corner = corners[vertex];
    var axis = vec3f(0.0, 1.0, 0.0);
    var length_m = p.size;
    var head = p.pos;
    if (SHAPE_STREAK) {
        let speed = length(p.vel);
        if (speed > 1e-4) {
            axis = p.vel / speed;
        } else {
            axis = vec3f(0.0, -1.0, 0.0);
        }
        length_m = speed * SHAPE_STRETCH + p.size;
    } else {
        var up = vec3f(0.0, 1.0, 0.0);
        if (abs(view.y) > 0.99) {
            up = vec3f(1.0, 0.0, 0.0);
        }
        axis = normalize(cross(view, cross(up, view)));
        head = p.pos + axis * (0.5 * p.size);
    }
    var side = cross(axis, view);
    if (dot(side, side) < 1e-8) {
        side = cross(vec3f(1.0, 0.0, 0.0), view);
    }
    side = normalize(side);
    var width = p.size;
    var energy = 1.0;
    let width_px = pixel_distance(p.pos, p.pos + side * width);
    if (width_px < SHAPE_MIN_PX) {
        let scale = SHAPE_MIN_PX / max(width_px, 1e-3);
        width = width * scale;
        energy = 1.0 / scale;
    }
    if (!SHAPE_STREAK) {
        length_m = width;
        head = p.pos + axis * (0.5 * width);
    }
    let tail = head - axis * length_m;
    let world = mix(tail, head, corner.y) + side * (0.5 * width * corner.x);
    out.position = frame.view_proj * vec4f(world, 1.0);
    out.uv = vec2f(corner.x, select(corner.y * 2.0 - 1.0, corner.y, SHAPE_STREAK));
    out.color = p.color * energy;
    out.dist = length(world - frame.camera_pos);
    return out;
}

fn scene_distance(pixel: vec2f, z: f32) -> f32 {
    let ndc = vec2f(pixel.x / frame.viewport.x * 2.0 - 1.0, 1.0 - pixel.y / frame.viewport.y * 2.0);
    let world_h = frame.inv_view_proj * vec4f(ndc, z, 1.0);
    return length(world_h.xyz / world_h.w - frame.camera_pos);
}

@fragment
fn fs_main(in: VsOut) -> @location(0) vec4f {
    var mask = 0.0;
    if (SHAPE_STREAK) {
        // Bright head, fading tail, soft across.
        let across = 1.0 - in.uv.x * in.uv.x;
        mask = across * smoothstep(0.0, 0.6, in.uv.y) * (1.0 - smoothstep(0.9, 1.0, in.uv.y) * 0.5);
    } else {
        let r2 = dot(in.uv, in.uv);
        mask = saturate(1.0 - r2);
        mask = mask * mask;
    }
    let z = textureLoad(scene_depth, vec2i(in.position.xy), 0);
    var fade = 1.0;
    if (z < 1.0) {
        fade = saturate((scene_distance(in.position.xy, z) - in.dist) / max(SHAPE_SOFT_DEPTH, 1e-3));
    }
    let coverage = mask * fade;
    if (coverage <= 0.0) {
        discard;
    }
    let c = in.color * coverage;
    let lum = dot(c, vec3f(0.2126, 0.7152, 0.0722));
    return vec4f(c, SHAPE_REACTIVE * smoothstep(0.0, 0.25, lum));
}
