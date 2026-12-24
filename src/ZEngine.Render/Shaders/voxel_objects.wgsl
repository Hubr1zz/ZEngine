// Real-time probes of a streamed world: the things that move in it (GiUniforms.objects, Streaming/GiObject.cs), and the
// baked light, which holds everything but them and the changed lights.

// The picture's probes as baked: louver open, sky, closed one after the other along z.
@group(0) @binding(16) var sh_baked: texture_3d<f32>;

// Baked coefficients of a probe of the window, mixed as the picture mixes them.
fn baked_sh(place: u32) -> vec4f {
    let world = gi.probe_first + vec3i(probe_cell(place));
    if (any(world < gi.picture_low) || any(world > gi.picture_high)) {
        return vec4f(0.0);
    }
    let size = textureDimensions(sh_baked);
    let texel = vec3u(world) & (size.xyx - vec3u(1u));
    let layer = vec3u(0u, 0u, size.x);
    var sh = textureLoad(sh_baked, texel, 0);
    if (size.z > 2u * size.x) {
        sh = mix(sh, textureLoad(sh_baked, texel + layer * 2u, 0), gi.baked_closed);
    }
    return sh + textureLoad(sh_baked, texel + layer, 0) * gi.baked_sky;
}

// What a ray of a probe meets of the objects (probe_meet.wgsl): surfel, then number of the object, then whether from the front.
const MET_NOTHING = 0xFFFFFFFFu;
const MET_SURFEL = 0x0FFFFFFFu;
const MET_OBJECT = 28u;
const MET_FRONT = 0x80000000u;

fn inverse_of(q: vec4f) -> vec4f {
    return vec4f(-q.xyz, q.w);
}

fn object_trace(number: u32, origin: vec3f, direction: vec3f, max_distance: f32, is_shadow: bool) -> VoxelHit {
    let o = gi.objects[number];
    let to_center = o.center - origin;
    let along = clamp(dot(to_center, direction), 0.0, max_distance);
    let beside = to_center - direction * along;
    // Places without an object have no strength.
    if (o.strength <= 0.0 || dot(beside, beside) > o.radius * o.radius) {
        return VoxelHit(max_distance, NO_SURFEL, false);
    }
    let back = inverse_of(o.rotation);
    let grid = Grid(o.origin, o.voxel_size, vec3u(1u), gi.tops.x * gi.tops.y * gi.tops.z + number, vec3u(0u));
    return grid_trace(grid, rotate(back, origin - o.position), rotate(back, direction), 0.0, max_distance, is_shadow);
}

// How much of a light the objects take away before max_distance.
fn object_shadow(origin: vec3f, direction: vec3f, max_distance: f32) -> f32 {
    var shadow = 0.0;
    for (var i = 0u; i < gi.object_count; i++) {
        if (gi.objects[i].strength > shadow && object_trace(i, origin, direction, max_distance, true).surfel != NO_SURFEL) {
            shadow = gi.objects[i].strength;
        }
    }
    return shadow;
}

// Grid of the light the last round of the bake read for its bounces, all of it as the picture mixes it. A bake stops after
// probe.bounces rounds, so this is less than what sh_baked holds. Its place is free in a window, which has no sky of its own.
const BAKED_BEFORE = FIRST_SKY;

// The light a surfel gave off in the last round of the bake, in the high bits of surfel_light.w: radiance (half), then
// shares of it (5 bits each): what came straight from the lights, and what its brightest light with a bounce row gave,
// and the slot of that light (3 bits). The low 3 bits are the slot of the change.
struct Baked {
    radiance: f32,
    direct_share: f32,
    row_share: f32,
    row_slot: u32,
};

fn unpack_baked(w: u32) -> Baked {
    return Baked(unpack2x16float(w).y, f32((w >> 11u) & 31u) / 31.0, f32((w >> 6u) & 31u) / 31.0, (w >> 3u) & 7u);
}

fn pack_baked(b: Baked) -> u32 {
    let shares = vec2u(round(clamp(vec2f(b.direct_share, b.row_share), vec2f(0.0), vec2f(1.0)) * 31.0));
    return (pack2x16float(vec2f(0.0, min(b.radiance, 65000.0))) & 0xFFFF0000u) | (shares.x << 11u) | (shares.y << 6u) | (b.row_slot << 3u);
}
