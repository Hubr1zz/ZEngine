// D23 particle draw (ParticlePass, after FogApply, before Taa): one quad (6 vertices) per live, lit particle
// (particle_live.wgsl), additive into hdr.fog, no sorting, no depth attachment. The quad is a
// velocity-stretched streak (head at the particle, tail behind it), a camera-facing sprite or a ripple lying on a
// surface (SHAPE_RING: vel is the surface normal, the ring grows to the particle's size over its life) or the rings a
// drop sends out on water (SHAPE_WAVE, the same way; multiplied into the picture instead of added). Narrower than
// SHAPE_MIN_PX pixels it is widened and dimmed by the same factor (energy kept), so sub-pixel drips neither vanish nor
// alias. Soft depth: the scene depth fades the particle out within SHAPE_SOFT_DEPTH meters in front of a surface and
// hides it behind. Alpha adds the TAA reactive weight (SHAPE_REACTIVE x coverage): taa_resolve trusts the current frame
// there, so fast thin streaks are not smeared into the history (fog apply writes alpha 1; reactive = alpha - 1).
// common.wgsl (Frame), particle_struct.wgsl and the type's generated shape constants are prepended at load time.

@group(0) @binding(0) var<uniform> frame: Frame;
@group(0) @binding(1) var<storage, read> particles: array<Particle>;
@group(0) @binding(2) var scene_depth: texture_depth_2d;
@group(0) @binding(3) var<storage, read> live: LiveParticles;

struct VsOut {
    @builtin(position) position: vec4f,
    @location(0) uv: vec2f,
    @location(1) color: vec3f,
    @location(2) dist: f32,
    @location(3) toward: vec2f,     // ring, wave: the way to the camera along the surface, in its tangent frame
    @location(4) age01: f32,
}

// Pixels between the projections of a and b (both in front of the camera).
fn pixel_distance(a: vec3f, b: vec3f) -> f32 {
    let ca = frame.view_proj * vec4f(a, 1.0);
    let cb = frame.view_proj * vec4f(b, 1.0);
    let d = (ca.xy / max(ca.w, 1e-5) - cb.xy / max(cb.w, 1e-5)) * 0.5 * frame.viewport;
    return length(d);
}

const RING_MARGIN: f32 = 1.3;       // quad half size over the ring radius

fn ring_vertex(p: Particle, corner: vec2f) -> VsOut {
    var out: VsOut;
    let tangent = surface_tangent(p.vel);
    let bitangent = cross(p.vel, tangent);
    let left = 1.0 - p.age / p.life;
    // Waves run at an even speed, the ripple on wet ground slows down.
    let radius = 0.5 * p.size * select(1.0 - 0.85 * left * left, 1.0 - left, SHAPE_WAVE);
    let world = p.pos + (tangent * corner.x + bitangent * corner.y) * (radius * RING_MARGIN);
    let view = frame.camera_pos - p.pos;
    let toward = vec2f(dot(view, tangent), dot(view, bitangent));
    out.position = frame.view_proj * vec4f(world, 1.0);
    out.uv = corner * RING_MARGIN;
    out.color = p.color;
    out.dist = length(world - frame.camera_pos);
    out.toward = toward / max(length(toward), 1e-4);
    out.age01 = 1.0 - left;
    return out;
}

// How much lighter (> 0) or darker the water gets. A packet of waves as in water_rain.wgsl: their number grows with the
// time, the short ones run ahead, the middle comes to rest. The slope towards the camera is the lighter one.
fn wave_tone(uv: vec2f, toward: vec2f, age01: f32) -> f32 {
    let r = length(uv);
    let phase = SHAPE_WAVE_RINGS * age01 * r * r * r;
    let packet = smoothstep(0.25, 0.55, r) * (1.0 - smoothstep(0.75, 1.0, r));
    // Rings finer than two pixels would only flicker.
    let seen = 1.0 - smoothstep(0.25, 0.5, fwidth(phase));
    return cos(phase * 6.2831853) * packet * seen * -dot(uv, toward) / max(r, 1e-4) * smoothstep(0.0, 0.08, age01);
}

// Two rings, the inner one fainter; the slope facing away from the camera mirrors the sky and is the brighter one.
fn ring_mask(uv: vec2f, toward: vec2f) -> f32 {
    let r = length(uv);
    let width = max(SHAPE_RING_WIDTH, fwidth(r) * SHAPE_MIN_PX);
    let outer = (r - 1.0) / width;
    let inner = (r - 0.55) / width;
    let rings = exp(-outer * outer) + 0.35 * exp(-inner * inner);
    return rings * (0.65 - 0.35 * dot(uv, toward) / max(r, 1e-4)) * SHAPE_RING_WIDTH / width;
}

@vertex
fn vs_main(@builtin(vertex_index) vertex: u32, @builtin(instance_index) instance: u32) -> VsOut {
    var out: VsOut;
    out.position = vec4f(0.0, 0.0, 2.0, 1.0);
    out.uv = vec2f(0.0);
    out.color = vec3f(0.0);
    out.dist = 0.0;
    out.toward = vec2f(0.0);
    out.age01 = 0.0;
    let p = particles[live.slots[instance]];
    let to_camera = frame.camera_pos - p.pos;
    let dist = length(to_camera);
    if (dist < 0.05) {
        return out;
    }
    let view = to_camera / dist;
    // Corners: u across (-1..1), v along (0 = tail, 1 = head) for streaks, -1..1 for sprites.
    var corners = array<vec2f, 6>(vec2f(-1.0, 0.0), vec2f(1.0, 0.0), vec2f(1.0, 1.0), vec2f(-1.0, 0.0), vec2f(1.0, 1.0), vec2f(-1.0, 1.0));
    let corner = corners[vertex];
    if (SHAPE_RING || SHAPE_WAVE) {
        return ring_vertex(p, vec2f(corner.x, corner.y * 2.0 - 1.0));
    }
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
        if (frame.extra_pixel > 0.0) {
            // Wider pixels: as much light in all as the sprite gives in the main picture, where it is widened less.
            let own = width_px * (1.0 + frame.extra_pixel);
            let drawn = max(width_px, SHAPE_MIN_PX) * (1.0 + frame.extra_pixel);
            energy = own * max(own, SHAPE_MIN_PX) / (drawn * drawn);
        }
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
    if (SHAPE_RING) {
        mask = ring_mask(in.uv, in.toward);
    } else if (SHAPE_WAVE) {
        mask = wave_tone(in.uv, in.toward, in.age01);
    } else if (SHAPE_STREAK) {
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
        let gap = scene_distance(in.position.xy, z) - in.dist;
        fade = saturate(gap / max(SHAPE_SOFT_DEPTH, 1e-3));
        if (SHAPE_RING || SHAPE_WAVE) {
            // Lies in the surface: seen only where the two are together.
            fade = saturate(1.0 - abs(gap) / max(SHAPE_SOFT_DEPTH, 1e-3));
        }
    }
    let coverage = mask * fade;
    if (SHAPE_WAVE) {
        let tone = clamp(in.color.r * coverage, -0.8, 0.8);
        return vec4f(vec3f(tone), SHAPE_REACTIVE * smoothstep(0.0, 0.25, abs(tone)));
    }
    if (coverage <= 0.0) {
        discard;
    }
    let c = in.color * coverage;
    let lum = dot(c, vec3f(0.2126, 0.7152, 0.0722));
    return vec4f(c, SHAPE_REACTIVE * smoothstep(0.0, 0.25, lum));
}
