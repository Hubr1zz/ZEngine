// The cluster grid lights and decals share (Cluster/ClusterGrid.cs, docs/渲染收尾.md 第 4 节): 16 x 9 screen tiles x 24
// exponential depth slices, built on the CPU every frame. One table: per cell (offset, light count | decal count << 16)
// into cluster_items, lights first. The pass declares the bindings `cluster`, `cluster_cells` and `cluster_items`.
// cluster_cell mirrors ClusterGrid.Slice / CellIndex.

struct Cluster {
    view_row: vec4f,    // dot((world, 1), view_row) = view depth (m)
    near: f32,
    scale: f32,         // slices per unit of ln(depth / near)
    enabled: u32,       // 0 = walk every light / decal (comparison path)
    decal_count: u32,
}

const CLUSTER_X: u32 = 16u;
const CLUSTER_Y: u32 = 9u;
const CLUSTER_Z: u32 = 24u;

struct ClusterCell {
    offset: u32,        // first light index in cluster_items; the decal indices follow the lights
    lights: u32,
    decals: u32,
}

// Cell of the pixel at frag (pixel coordinates) whose surface is at world.
fn cluster_cell(frag: vec2f, world: vec3f) -> ClusterCell {
    let depth = dot(vec4f(world, 1.0), cluster.view_row);
    let slice = u32(clamp(floor(log(max(depth, cluster.near) / cluster.near) * cluster.scale), 0.0, f32(CLUSTER_Z - 1u)));
    let tile = min(vec2u(frag / frame.viewport * vec2f(f32(CLUSTER_X), f32(CLUSTER_Y))), vec2u(CLUSTER_X - 1u, CLUSTER_Y - 1u));
    let c = cluster_cells[(slice * CLUSTER_Y + tile.y) * CLUSTER_X + tile.x];
    return ClusterCell(c.x, c.y & 0xFFFFu, c.y >> 16u);
}

// Debug color of a count: black 0, through red and yellow to white at 64 and more.
fn cluster_heat(count: u32) -> vec3f {
    let c = f32(count);
    return saturate(vec3f(c / 4.0, c / 16.0, c / 64.0));
}
