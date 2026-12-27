// S5 shallow water, shared by water_sim.wgsl and water.wgsl. Mirrors GpuDriven/Water/WaterSystem.cs (WaterUniforms)
// and WaterMath (CPU reference of the pipe model).

struct WaterUniforms {
    origin: vec2f,          // world xz of cell (0, 0)'s corner
    cell: f32,              // cell size (m)
    n: u32,                 // cells per side
    dt: f32,                // seconds per simulation step
    gravity: f32,
    damping: f32,           // flow multiplier per step (exp(-water.damping x dt))
    mover_count: u32,
    absorb: f32,            // water.absorb (1/m)
    material: u32,          // field_water material index
    edge_fade: f32,         // water.edge_fade (m of depth)
    _pad: u32,
    movers: array<vec4f, 4>,  // xyz centre, w radius
    reflection: vec4f,      // planar reflection: y reflectivity straight down, z distortion (m per normal tilt)
}

// Height of mover spheres inside the water column of world (x, z) between the bed b and the surface b + d: the water
// they displace (S5 7.2), so the pipe model pushes it away and lets it flow back behind them.
fn occupancy(xz: vec2f, b: f32, d: f32) -> f32 {
    var occ = 0.0;
    for (var m = 0u; m < water.mover_count; m++) {
        let mover = water.movers[m];
        let rho2 = dot(xz - mover.xz, xz - mover.xz);
        let r2 = mover.w * mover.w;
        if (rho2 >= r2) {
            continue;
        }
        let half = sqrt(r2 - rho2);
        occ = occ + max(min(mover.y + half, b + d) - max(mover.y - half, b), 0.0);
    }
    return occ;
}

fn cell_center(i: u32, j: u32) -> vec2f {
    return water.origin + (vec2f(f32(i), f32(j)) + 0.5) * water.cell;
}
