// S5 grass interaction: the displacement window around the player (GrassSystem). Texel = (push x, push z, flatten, 0);
// last frame's texture is read shifted by the window move, decays toward 0 (grass.recover_seconds) and every mover
// stamps an outward push and a flattening around itself, both by the length of the frame (RenderClock.FrameSeconds).
// Presentation only (D10): nothing reads it back.

@group(0) @binding(0) var<uniform> grass: GrassUniforms;
@group(0) @binding(1) var previous: texture_2d<f32>;
@group(0) @binding(2) var next: texture_storage_2d<rgba16float, write>;

// Share of a mover's push a texel takes this frame, from the share s of a 1/60 s frame: frames that add up to 1/60 s
// take s between them, so grass is pushed aside at the same speed at any frame rate. A frame of exactly 1/60 s takes s
// itself (the fixed clock of headless runs and tests).
fn push_share(s: f32) -> f32 {
    if (abs(grass.stamp - 1.0) < 1e-5) {
        return s;
    }
    if (grass.stamp <= 0.0) {
        return 0.0;
    }
    return 1.0 - pow(max(1.0 - s, 0.0), grass.stamp);
}

@compute @workgroup_size(8, 8)
fn grass_interact(@builtin(global_invocation_id) gid: vec3u) {
    let dims = textureDimensions(next);
    if (gid.x >= dims.x || gid.y >= dims.y) {
        return;
    }
    let src = vec2i(gid.xy) + grass.shift;
    var d = vec4f(0.0);
    if (src.x >= 0 && src.y >= 0 && src.x < i32(dims.x) && src.y < i32(dims.y)) {
        d = textureLoad(previous, vec2u(src), 0) * grass.decay;
    }
    let world = grass.window_origin + (vec2f(gid.xy) + 0.5) * grass.texel;
    for (var m = 0u; m < grass.mover_count; m++) {
        let mover = grass.movers[m];
        if (mover.radius <= 0.0) {
            continue;
        }
        let v = world - mover.pos.xz;
        let dist = length(v);
        let reach = mover.radius * 1.6;
        if (dist >= reach) {
            continue;
        }
        let s = 1.0 - smoothstep(mover.radius * 0.5, reach, dist);
        let dir = select(vec2f(1.0, 0.0), v / dist, dist > 1e-4);
        d = vec4f(mix(d.xy, dir * grass.push, push_share(s)), max(d.z, s * grass.flatten), 0.0);
    }
    textureStore(next, gid.xy, d);
}
