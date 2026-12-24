// Shared by the shaders of the real-time probes (D22; VoxelGi/VoxelGi.cs fills the buffers; each file declares the bindings
// that only some of them use). The sparse voxels and voxel_trace mirror VoxelScene.cs.
//
// In a streamed world (is_delta) the grids are windows that wrap around: coordinates count from the corner of the window,
// top_place and probe_place say where in the buffers they are. The probes then hold only what lights that differ from the
// bake change: the open grids are lit by those lights as they are now, the closed ones by the same lights as baked.

struct GiLight {
    position: vec3f,
    kind: u32, // LightType: 0 directional, 1 point, 2 spot
    direction: vec3f,
    luminous: f32,
    range: f32,
    inner_cos: f32,
    outer_cos: f32,
    cull_distance_squared: f32,
    // Which of the lights with a bounce row it is (at most ROW_SLOTS count), else NO_ROW.
    row_slot: u32,
    // How much of it goes into the open and the closed grids.
    share_open: f32,
    share_closed: f32,
    // is_delta: LIGHT_BAKED, LIGHT_NOW. Both = as it was baked, so it only counts where a moving thing is. Else LIGHT_SKY.
    state: u32,
};

// A thing that moves in a streamed world: its voxels are a grid of one top in its own space (voxel_objects.wgsl).
struct GiObject {
    position: vec3f,
    voxel_size: f32,
    rotation: vec4f, // quaternion, its space -> world
    origin: vec3f, // lowest corner of its voxels, in its space
    strength: f32, // 1, less near the edge of the window
    center: vec3f, // sphere around it, in the world
    radius: f32,
};

struct GiUniforms {
    voxel_origin: vec3f,
    voxel_size: f32,
    tops: vec3u,
    block_offset: u32,
    probe_origin: vec3f,
    probe_spacing: f32,
    probe_dims: vec3u,
    top_offset: u32,
    // Row of the world -> light rotation that gives the height on the louver cookie, in texels.
    cookie_y: vec4f,
    cookie_period: f32,
    has_two_states: u32,
    main_light: i32,
    light_count: u32,
    miss_radiance: f32,
    rays: u32,
    probe_count: u32,
    sky_radiance: f32,
    far_count: u32,
    is_delta: u32,
    object_count: u32,
    // How the picture mixes the baked grids: share of the closed louver, factor of the sky. Set while there are objects.
    baked_closed: f32,
    // Palette row of each row slot.
    slot_rows: array<vec4u, 2>,
    // Place of the window's first top and first probe in the buffers.
    top_shift: vec3u,
    baked_sky: f32,
    probe_shift: vec3u,
    pad3: u32,
    // World coordinates of the window's first probe, and of the first and last probe the picture's window has.
    probe_first: vec3i,
    pad4: u32,
    picture_low: vec3i,
    pad5: u32,
    picture_high: vec3i,
    pad6: u32,
    // The part of the window that stays when it moves (m).
    kept_low: vec3f,
    pad7: u32,
    kept_high: vec3f,
    pad8: u32,
    // First and last probes, from the corner of the window, between which the previous and the current result show.
    before_low: vec3f,
    pad9: u32,
    before_high: vec3f,
    pad10: u32,
    now_low: vec3f,
    pad11: u32,
    now_high: vec3f,
    pad12: u32,
    // Lamps whose beam in the fog lights the probes (voxel_beams.wgsl), and the box they reach (m).
    beam_low: vec3f,
    beam_count: u32,
    beam_high: vec3f,
    beam_scale: f32, // fog.albedo x fog.inscatter_scale
    fog_density: f32,
    fog_height_density: f32,
    fog_height_base: f32,
    fog_height_falloff: f32,
    objects: array<GiObject, 8>,
    lights: array<GiLight, 64>,
    beams: array<GiLight, 8>,
};

// One dispatch: items [first, first + count) and what it does with them.
struct GiDispatch {
    first: u32,
    count: u32,
    // voxel_light: 0 no light from the probes yet, 1 from their first bounce, 2 from all bounces. probe_smooth: axis.
    mode: u32,
    pad: u32,
};

struct Surfel {
    place: u32,
    normal: u32,
    light: u32,
    voxel: u32,
};

// Emissive triangle that is partly outside the voxels (sky panels, backdrops): tested one by one.
struct FarTriangle {
    corner: vec3f,
    light: u32,
    edge1: vec3f,
    pad0: u32,
    edge2: vec3f,
    pad1: u32,
};

@group(0) @binding(0) var<uniform> gi: GiUniforms;
@group(0) @binding(1) var<uniform> job: GiDispatch;
@group(0) @binding(2) var<storage, read> occupancy: array<u32>;
@group(0) @binding(3) var<storage, read> voxels: array<u32>;
@group(0) @binding(4) var<storage, read> surfels: array<Surfel>;

// What a ray of a probe hit: a surfel, HIT_FAR + a far triangle, or one of these two.
const HIT_FAR = 0x80000000u;
const HIT_NOTHING = 0xFFFFFFFFu;
const HIT_BACK = 0xFFFFFFFEu;

const PI = 3.14159265;
const SH_Y0 = 0.282094792;
const SH_Y1 = 0.488602512;

// Grids of L1 coefficients behind each other in a probe buffer; the raw one also gets a grid of (palette row, share).
const ALL_OPEN = 0u;
const ALL_CLOSED = 1u;
const ALL_SKY = 2u;
const FIRST_OPEN = 3u;
const FIRST_CLOSED = 4u;
const FIRST_SKY = 5u;
const PROBE_STATES = 6u;

const CASTS_SHADOW = 0x08000000u;
const DOUBLE_SIDED = 0x10000000u;
const EMISSIVE = 0x20000000u;
const PLANE_SLACK = 0.1;
const EDGE_SLACK = 0.05;
const ROW_SLOTS = 8u;
const NO_ROW = 0xFFFFFFFFu;
const NO_SURFEL = 0xFFFFFFFFu;
// Place in a probe list without a probe.
const NO_PROBE = 0xFFFFFFFFu;
const COUNT_BITS = 4u;
const LIGHT_BAKED = 1u;
const LIGHT_NOW = 2u;
const LIGHT_SKY = 4u; // its light goes into the sky grids

struct VoxelHit {
    distance: f32,
    surfel: u32,
    front: bool,
};

fn rotate(q: vec4f, v: vec3f) -> vec3f {
    let t = 2.0 * cross(q.xyz, v);
    return v + q.w * t + cross(q.xyz, t);
}

// Direction r of ProbeBaker.FibonacciSphere.
fn fibonacci(r: u32) -> vec3f {
    let z = 1.0 - (2.0 * f32(r) + 1.0) / f32(gi.rays);
    let radius = sqrt(max(1.0 - z * z, 0.0));
    let phi = PI * (3.0 - sqrt(5.0)) * f32(r);
    return vec3f(radius * cos(phi), radius * sin(phi), z);
}

fn voxel_bit(c: vec3u) -> u32 {
    return (c.x & 3u) | ((c.y & 3u) << 2u) | ((c.z & 3u) << 4u);
}

fn is_marked(word: u32, bit: u32) -> bool {
    return ((occupancy[word + (bit >> 5u)] >> (bit & 31u)) & 1u) != 0u;
}

fn cell_index(c: vec3u, dims: vec3u) -> u32 {
    return c.x + dims.x * (c.y + dims.y * c.z);
}

// Voxels to go through: the window or scene (world_grid), or those of an object.
struct Grid {
    origin: vec3f,
    size: f32,
    tops: vec3u,
    first: u32, // number of its first top in the buffers
    shift: vec3u,
};

fn world_grid() -> Grid {
    return Grid(gi.voxel_origin, gi.voxel_size, gi.tops, 0u, gi.top_shift);
}

fn wrapped(c: vec3u, dims: vec3u) -> vec3u {
    return select(c, c - dims, c >= dims);
}

// Number of the top of a voxel in the buffers; its blocks and bricks lie together.
fn top_place(grid: Grid, c: vec3u) -> u32 {
    return grid.first + cell_index(wrapped((c >> vec3u(6u)) + grid.shift, grid.tops), grid.tops);
}

// Coordinates of a top from its number.
fn top_cell(place: u32) -> vec3u {
    let c = vec3u(place % gi.tops.x, place / gi.tops.x % gi.tops.y, place / (gi.tops.x * gi.tops.y));
    return wrapped(c + gi.tops - gi.top_shift, gi.tops);
}

fn brick_place(c: vec3u, top: u32) -> u32 {
    let b = (c >> vec3u(2u)) & vec3u(15u);
    return (top << 12u) | b.x | (b.y << 4u) | (b.z << 8u);
}

// Number of a probe in the buffers.
fn probe_place(c: vec3u) -> u32 {
    return cell_index(wrapped(c + gi.probe_shift, gi.probe_dims), gi.probe_dims);
}

// Coordinates of a probe from its number.
fn probe_cell(place: u32) -> vec3u {
    let c = vec3u(place % gi.probe_dims.x, place / gi.probe_dims.x % gi.probe_dims.y, place / (gi.probe_dims.x * gi.probe_dims.y));
    return wrapped(c + gi.probe_dims - gi.probe_shift, gi.probe_dims);
}

// Edge of the largest empty cell around a voxel, 0 when the voxel itself is occupied.
fn empty_size(grid: Grid, c: vec3u) -> u32 {
    let place = top_place(grid, c);
    let top = gi.top_offset + place * 2u;
    if ((occupancy[top] | occupancy[top + 1u]) == 0u) {
        return 64u;
    }
    if (!is_marked(top, voxel_bit(c >> vec3u(4u)))) {
        return 16u;
    }
    if (!is_marked(gi.block_offset + ((place << 6u) | voxel_bit(c >> vec3u(4u))) * 2u, voxel_bit(c >> vec3u(2u)))) {
        return 4u;
    }
    if (!is_marked(brick_place(c, place) * 3u, voxel_bit(c))) {
        return 1u;
    }
    return 0u;
}

fn surfel_place(s: Surfel) -> vec3f {
    return vec3f(vec3u(s.place, s.place >> 9u, s.place >> 18u) & vec3u(511u)) / 511.0;
}

fn surfel_normal(s: Surfel) -> vec3f {
    let e = unpack2x16snorm(s.normal);
    var n = vec3f(e, 1.0 - abs(e.x) - abs(e.y));
    let fold = max(-n.z, 0.0);
    n.x -= select(-fold, fold, n.x >= 0.0);
    n.y -= select(-fold, fold, n.y >= 0.0);
    return normalize(n);
}

// From the lowest corner of its top, in voxels.
fn surfel_in_top(s: Surfel) -> vec3f {
    let brick = s.voxel >> 6u;
    let cell = (vec3u(brick, brick >> 4u, brick >> 8u) & vec3u(15u)) * 4u + (vec3u(s.voxel, s.voxel >> 2u, s.voxel >> 4u) & vec3u(3u));
    return vec3f(cell) + surfel_place(s);
}

fn surfel_position(s: Surfel) -> vec3f {
    return gi.voxel_origin + (vec3f(top_cell(s.voxel >> 18u) * 64u) + surfel_in_top(s)) * gi.voxel_size;
}

// Distance to the plane of a surfel of the world.
fn distance_to(index: u32, origin: vec3f, direction: vec3f) -> f32 {
    let s = surfels[index];
    let n = surfel_normal(s);
    let slope = dot(direction, n);
    if (abs(slope) < 1e-5) {
        return distance(surfel_position(s), origin);
    }
    return dot(surfel_position(s) - origin, n) / slope;
}

fn surfel_reflect(s: Surfel) -> f32 {
    let root = f32(s.light & 255u) / 255.0;
    return root * root;
}

// Whether a point of its plane belongs to the surface, by the box it reaches in its voxel.
fn is_in_box(s: Surfel, p: vec3f) -> bool {
    if ((s.place & EMISSIVE) != 0u) {
        return true;
    }
    let low = vec3f((vec3u(s.light) >> vec3u(8u, 12u, 16u)) & vec3u(15u)) / 15.0 - EDGE_SLACK;
    let high = vec3f((vec3u(s.light) >> vec3u(20u, 24u, 28u)) & vec3u(15u)) / 15.0 + EDGE_SLACK;
    return all(p >= low) && all(p <= high);
}

// Closest surfel of an occupied voxel whose plane the ray crosses between from and to (voxels).
fn voxel_cross(grid: Grid, c: vec3u, o: vec3f, dir: vec3f, start: f32, end: f32, is_shadow: bool) -> VoxelHit {
    let brick = brick_place(c, top_place(grid, c)) * 3u;
    let bit = voxel_bit(c);
    let below = (1u << (bit & 31u)) - 1u;
    var rank = occupancy[brick + 2u];
    if (bit < 32u) {
        rank += countOneBits(occupancy[brick] & below);
    } else {
        rank += countOneBits(occupancy[brick]) + countOneBits(occupancy[brick + 1u] & below);
    }
    let record = voxels[rank];
    var hit = VoxelHit(0.0, NO_SURFEL, false);
    var best = end;
    for (var i = 0u; i < (record & ((1u << COUNT_BITS) - 1u)); i++) {
        let index = (record >> COUNT_BITS) + i;
        let s = surfels[index];
        if (is_shadow && (s.place & CASTS_SHADOW) == 0u) {
            continue;
        }
        let n = surfel_normal(s);
        let slope = dot(dir, n);
        // The twin of a double-sided surfel stands for its back.
        if (abs(slope) < 1e-5 || (slope > 0.0 && (s.place & DOUBLE_SIDED) != 0u)) {
            continue;
        }
        let at = dot(vec3f(c) + surfel_place(s) - o, n) / slope;
        if (at <= 0.0 || at < start || at >= best || !is_in_box(s, o + dir * at - vec3f(c))) {
            continue;
        }
        best = at;
        hit = VoxelHit(at * grid.size, index, slope < 0.0);
    }
    return hit;
}

// Closest surfel between min_distance and max_distance meters, NO_SURFEL when there is none; is_shadow = the first that
// casts shadows.
fn grid_trace(grid: Grid, origin: vec3f, direction: vec3f, min_distance: f32, max_distance: f32, is_shadow: bool) -> VoxelHit {
    let miss = VoxelHit(max_distance, NO_SURFEL, false);
    let o = (origin - grid.origin) / grid.size;
    let dir = select(direction, vec3f(1e-7), abs(direction) < vec3f(1e-7));
    let inverse = 1.0 / dir;
    let forward = dir > vec3f(0.0);
    let dims = vec3i(grid.tops * 64u);
    let t0 = -o * inverse;
    let t1 = (vec3f(dims) - o) * inverse;
    let lows = min(t0, t1);
    let highs = max(t0, t1);
    let near = max(max(lows.x, lows.y), max(lows.z, min_distance / grid.size));
    let far = min(min(highs.x, highs.y), min(highs.z, max_distance / grid.size));
    if (near >= far) {
        return miss;
    }
    var cell = clamp(vec3i(floor(o + dir * near)), vec3i(0), dims - vec3i(1));
    var t = near;
    for (var step = 0; step < 4096; step++) {
        let empty = empty_size(grid, vec3u(cell));
        let size = max(i32(empty), 1);
        let low = cell & vec3i(-size);
        let borders = (vec3f(select(low, low + vec3i(size), forward)) - o) * inverse;
        let exit = min(borders.x, min(borders.y, borders.z));
        if (empty == 0u) {
            let hit = voxel_cross(grid, vec3u(cell), o, dir, t - PLANE_SLACK, min(exit + PLANE_SLACK, far), is_shadow);
            if (hit.surfel != NO_SURFEL) {
                return hit;
            }
        }
        if (exit >= far) {
            return miss;
        }
        t = max(t, exit);
        let inside = clamp(vec3i(floor(o + dir * exit)), low, low + vec3i(size - 1));
        let beyond = select(low - vec3i(1), low + vec3i(size), forward);
        if (borders.x == exit) {
            cell = vec3i(beyond.x, inside.yz);
        } else if (borders.y == exit) {
            cell = vec3i(inside.x, beyond.y, inside.z);
        } else {
            cell = vec3i(inside.xy, beyond.z);
        }
        if (any(cell < vec3i(0)) || any(cell >= dims)) {
            return miss;
        }
    }
    return miss;
}

struct Arrival {
    irradiance: f32, // 0 = none
    distance: f32,
    direction: vec3f, // to the light
};

const SHADOW_OFFSET = 2e-3;

// What a light would give a surface that faces it, without a shadow. least = square of the distance it comes to at most (m²).
fn arrival_in_air(light: GiLight, p: vec3f, least: f32) -> Arrival {
    var a = Arrival(light.luminous, 1e5, -light.direction);
    if (light.kind == 0u) {
        return a;
    }
    let offset = light.position - p;
    let square = max(dot(offset, offset), 1e-4);
    if (square > light.cull_distance_squared) {
        a.irradiance = 0.0;
        return a;
    }
    a.distance = sqrt(square);
    a.direction = offset / a.distance;
    a.irradiance /= max(square, least);
    if (light.range > 0.0) {
        let window = clamp(1.0 - pow(a.distance / light.range, 4.0), 0.0, 1.0);
        a.irradiance *= window * window;
    }
    if (light.kind == 2u) {
        a.irradiance *= smoothstep(light.outer_cos, light.inner_cos, dot(-a.direction, light.direction));
    }
    return a;
}

// A wall between a place and a light.
fn is_walled(start: vec3f, a: Arrival) -> bool {
    return voxel_trace(start, a.direction, 0.0, a.distance - SHADOW_OFFSET, true).surfel != NO_SURFEL;
}

fn voxel_trace(origin: vec3f, direction: vec3f, min_distance: f32, max_distance: f32, is_shadow: bool) -> VoxelHit {
    return grid_trace(world_grid(), origin, direction, min_distance, max_distance, is_shadow);
}
