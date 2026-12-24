// S5 shallow water: virtual pipe method (O'Brien & Hodgins 1995, Mei et al. 2007) on the patch grid. Per step two
// dispatches: water_flux updates each cell's four outflows from the surface height differences (bed + displaced water
// + depth), scaled so a cell never sends more than it holds; water_depth moves the water. Closed walls at the patch
// edge. In-place updates are race-free: water_flux reads depths and writes only its own flows, water_depth reads flows
// and writes only its own depth. Presentation only (D10): nothing reads it back.

@group(0) @binding(0) var<uniform> water: WaterUniforms;
@group(0) @binding(1) var<storage, read> bed: array<f32>;
@group(0) @binding(2) var<storage, read_write> depth: array<f32>;
@group(0) @binding(3) var<storage, read_write> flux: array<vec4f>;   // outflow (m^3/s) to -x, +x, -z, +z

fn surface(i: u32, j: u32) -> f32 {
    let k = j * water.n + i;
    let b = bed[k];
    let d = depth[k];
    return b + d + occupancy(cell_center(i, j), b, d);
}

@compute @workgroup_size(8, 8)
fn water_flux(@builtin(global_invocation_id) gid: vec3u) {
    let n = water.n;
    if (gid.x >= n || gid.y >= n) {
        return;
    }
    let i = gid.x;
    let j = gid.y;
    let k = j * n + i;
    let h = surface(i, j);
    // Pipe cross-section l^2, length l: df = dt x g x l^2 x dh / l.
    let a = water.dt * water.gravity * water.cell;
    let old = flux[k] * water.damping;
    var f = vec4f(0.0);
    if (i > 0u) {
        f.x = max(old.x + a * (h - surface(i - 1u, j)), 0.0);
    }
    if (i + 1u < n) {
        f.y = max(old.y + a * (h - surface(i + 1u, j)), 0.0);
    }
    if (j > 0u) {
        f.z = max(old.z + a * (h - surface(i, j - 1u)), 0.0);
    }
    if (j + 1u < n) {
        f.w = max(old.w + a * (h - surface(i, j + 1u)), 0.0);
    }
    let total = f.x + f.y + f.z + f.w;
    if (total > 0.0) {
        f = f * min(depth[k] * water.cell * water.cell / (total * water.dt), 1.0);
    }
    flux[k] = f;
}

@compute @workgroup_size(8, 8)
fn water_depth(@builtin(global_invocation_id) gid: vec3u) {
    let n = water.n;
    if (gid.x >= n || gid.y >= n) {
        return;
    }
    let i = gid.x;
    let j = gid.y;
    let k = j * n + i;
    let out = flux[k];
    var inflow = 0.0;
    if (i > 0u) {
        inflow = inflow + flux[k - 1u].y;
    }
    if (i + 1u < n) {
        inflow = inflow + flux[k + 1u].x;
    }
    if (j > 0u) {
        inflow = inflow + flux[k - n].w;
    }
    if (j + 1u < n) {
        inflow = inflow + flux[k + n].z;
    }
    let volume = water.dt * (inflow - (out.x + out.y + out.z + out.w));
    depth[k] = max(depth[k] + volume / (water.cell * water.cell), 0.0);
}
