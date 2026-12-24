// S5 grass, shared by grass_gen.wgsl, grass_interact.wgsl and grass.wgsl (after gpu_instances.wgsl). Mirrors
// GpuDriven/Grass/GrassSystem.cs (GrassUniforms) and GrassField.cs (field_sample, GrassMath).

struct Mover {
    pos: vec3f,
    radius: f32,      // 0 = inactive (off the ground)
}

struct GrassUniforms {
    field_min: vec2f,
    field_size: f32,
    chunk_size: f32,
    ground_dims: vec2u,       // height samples
    density_dims: vec2u,      // density / dryness samples
    grid: u32,                // candidate blades per chunk side
    height_min: f32,
    height_max: f32,
    width: f32,
    bend: f32,
    material: u32,
    first_instance: u32,      // first grass slot in the instance buffer
    slot_capacity: u32,       // instances per chunk slot
    groups_per_slot: u32,     // slot_capacity / 256
    first_cell: u32,
    thin_start: f32,
    max_distance: f32,
    fade_width: f32,
    interaction: u32,         // 1 = displacement window active
    window_origin: vec2f,     // world xz of texel (0, 0)'s corner, this frame
    window_prev: vec2f,       // the same for the previous frame's texture
    texel: f32,               // window texel size (m)
    decay: f32,               // per-frame displacement decay
    push: f32,
    flatten: f32,
    shift: vec2i,             // this frame's origin - previous origin, in texels
    mover_count: u32,
    stamp: f32,               // this frame's length in 1/60 s: how far the movers' push blends in (grass_interact.wgsl)
    _pad1: u32,
    _pad2: u32,
    movers: array<Mover, 4>,  // offset 144
}

fn pcg(v: u32) -> u32 {
    let state = v * 747796405u + 2891336453u;
    let word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

fn unit(h: u32) -> f32 {
    return f32(h >> 8u) / 16777216.0;
}

// Bilinear sample of a corner-aligned field grid (FieldGrid.Sample); channel c of an rgba texture.
fn field_sample(tex: texture_2d<f32>, dims: vec2u, x: f32, z: f32, c: u32) -> f32 {
    let wmax = f32(dims.x - 1u);
    let hmax = f32(dims.y - 1u);
    let u = clamp((x - grass.field_min.x) / grass.field_size * wmax, 0.0, wmax);
    let v = clamp((z - grass.field_min.y) / grass.field_size * hmax, 0.0, hmax);
    let i = min(u32(u), dims.x - 2u);
    let j = min(u32(v), dims.y - 2u);
    let fu = u - f32(i);
    let fv = v - f32(j);
    let a = textureLoad(tex, vec2u(i, j), 0)[c];
    let b = textureLoad(tex, vec2u(i + 1u, j), 0)[c];
    let cc = textureLoad(tex, vec2u(i, j + 1u), 0)[c];
    let d = textureLoad(tex, vec2u(i + 1u, j + 1u), 0)[c];
    let top = a + (b - a) * fu;
    let bottom = cc + (d - cc) * fu;
    return top + (bottom - top) * fv;
}
