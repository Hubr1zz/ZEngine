// S5 grass generation: writes the blades of the chunks that entered the resident ring this frame (GrassSystem jobs).
// One workgroup per 256 candidates of a slot; candidate i of chunk (cx, cz) depends only on (cx, cz, i) and the maps, so a
// chunk regenerates identically. CPU mirror: GrassMath.Blade.

struct Job {
    slot: u32,
    cx: i32,
    cz: i32,
    valid: u32,   // 0 = chunk outside the field: clear the slot
}

@group(0) @binding(0) var<uniform> grass: GrassUniforms;
@group(0) @binding(1) var<storage, read_write> instances: array<DrawInstance>;
@group(0) @binding(2) var<storage, read> jobs: array<Job>;
@group(0) @binding(3) var ground_tex: texture_2d<f32>;
@group(0) @binding(4) var density_tex: texture_2d<f32>;

fn sign_not_zero(v: f32) -> f32 {
    return select(-1.0, 1.0, v >= 0.0);
}

fn oct_encode(n: vec3f) -> u32 {
    var p = n.xy / (abs(n.x) + abs(n.y) + abs(n.z));
    if (n.z < 0.0) {
        p = vec2f((1.0 - abs(p.y)) * sign_not_zero(p.x), (1.0 - abs(p.x)) * sign_not_zero(p.y));
    }
    return pack2x16snorm(p);
}

fn blade(cx: i32, cz: i32, index: u32) -> DrawInstance {
    var inst: DrawInstance;
    let g = grass.grid;
    if (index >= g * g) {
        return inst;
    }
    let h1 = pcg((bitcast<u32>(cx) * 73856093u) ^ (bitcast<u32>(cz) * 19349663u) ^ (index * 83492791u));
    let h2 = pcg(h1);
    let h3 = pcg(h2);
    let h4 = pcg(h3);
    let h5 = pcg(h4);
    let h6 = pcg(h5);
    let size = grass.chunk_size;
    let step = size / f32(g);
    let x = f32(cx) * size + (f32(index % g) + unit(h1)) * step;
    let z = f32(cz) * size + (f32(index / g) + unit(h2)) * step;
    let lo = grass.field_min;
    if (x < lo.x || z < lo.y || x > lo.x + grass.field_size || z > lo.y + grass.field_size) {
        return inst;
    }
    let density = clamp(field_sample(density_tex, grass.density_dims, x, z, 0u), 0.0, 1.0);
    if (unit(h3) >= density) {
        return inst;
    }
    let y = field_sample(ground_tex, grass.ground_dims, x, z, 0u);
    let yaw = unit(h5) * 6.2831853;
    let facing = vec3f(cos(yaw), 0.0, sin(yaw));
    let dryness = clamp(field_sample(density_tex, grass.density_dims, x, z, 1u), 0.0, 1.0);
    let luminance = 0.8 + 0.4 * unit(h6);
    inst.pos = vec3f(x, y, z);
    inst.width = grass.width * (0.75 + 0.5 * unit(h4 ^ 0x85EBCA6Bu));
    inst.axis = oct_encode(vec3f(0.0, 1.0, 0.0));
    inst.facing = oct_encode(facing);
    inst.shade = oct_encode(normalize(vec3f(0.0, 1.0, 0.0) + facing * 0.35));
    inst.height = (grass.height_min + (grass.height_max - grass.height_min) * unit(h4)) * (0.55 + 0.45 * density);
    inst.bend = grass.bend * (0.4 + 0.6 * unit(h6 ^ 0x9E3779B9u));
    inst.look = pack2x16unorm(vec2f(luminance * 0.5, unit(pcg(h6))));
    inst.material_kind = (grass.material & 0xFFFFu) | (KIND_BLADE << 16u);
    inst.seed = pcg(h5 ^ 0xC2B2AE35u);
    inst.extra = u32(round(dryness * 255.0));
    return inst;
}

@compute @workgroup_size(256)
fn grass_gen(@builtin(workgroup_id) wid: vec3u, @builtin(local_invocation_index) li: u32) {
    let job = jobs[wid.x / grass.groups_per_slot];
    let index = (wid.x % grass.groups_per_slot) * 256u + li;
    var inst: DrawInstance;
    if (job.valid != 0u) {
        inst = blade(job.cx, job.cz, index);
    }
    inst.cell = grass.first_cell + job.slot;
    instances[grass.first_instance + job.slot * grass.slot_capacity + index] = inst;
}
