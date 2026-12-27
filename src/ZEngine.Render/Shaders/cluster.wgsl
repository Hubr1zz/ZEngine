// The cluster grid lights and decals share (Cluster/ClusterGrid.cs, docs/渲染收尾.md 第 4 节): 16 x 9 screen tiles x 24
// exponential depth slices, built on the CPU every frame. One table: per cell (offset, light count | decal count << 16)
// into cluster_items, lights first. The pass declares the bindings `cluster`, `cluster_cells` and `cluster_items`
// (ClusterResources.LayoutEntries / Entries). cluster_cell mirrors ClusterGrid.Slice / CellIndex. Every light loop walks a LightWalk
// (lights_at for a pixel, lights_near for a position); what one light gives is in shade_light.wgsl.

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

// The lights to walk at a place: `count` entries, entry k = cluster_items[offset + k] of a cell, or light k itself when
// the place has no cell (cluster.enabled = 0, or it is not in the picture). Ascending light index either way, so a sum
// over them keeps its order; a light a cell leaves out is one whose range does not reach it, which adds nothing.
struct LightWalk {
    offset: u32,
    count: u32,
    clustered: bool,
}

fn cell_lights(cell: ClusterCell) -> LightWalk {
    if (cluster.enabled == 0u) {
        return LightWalk(0u, frame.light_count, false);
    }
    return LightWalk(cell.offset, cell.lights, true);
}

// For a pixel (frag) whose surface is at world.
fn lights_at(frag: vec2f, world: vec3f) -> LightWalk {
    return cell_lights(cluster_cell(frag, world));
}

// For a point known only by its position (a froxel sample): the cell of where it shows in the picture. The
// grid only holds what the camera sees (ClusterGrid.Range drops spheres off screen or nearer than cluster.near), so a
// point outside the picture walks every light.
fn lights_near(world: vec3f) -> LightWalk {
    let everything = LightWalk(0u, frame.light_count, false);
    if (cluster.enabled == 0u || dot(vec4f(world, 1.0), cluster.view_row) < cluster.near) {
        return everything;
    }
    let clip = frame.view_proj_nojitter * vec4f(world, 1.0);
    if (clip.w <= 0.0) {
        return everything;
    }
    let pixel = vec2f(clip.x / clip.w * 0.5 + 0.5, 0.5 - clip.y / clip.w * 0.5) * frame.viewport;
    if (any(pixel < vec2f(0.0)) || any(pixel >= frame.viewport)) {
        return everything;
    }
    return cell_lights(cluster_cell(pixel, world));
}

// Index into `lights` of entry k of a walk.
fn walked_light(walk: LightWalk, k: u32) -> u32 {
    if (walk.clustered) {
        return cluster_items[walk.offset + k];
    }
    return k;
}

// Debug color of a count: black 0, through red and yellow to white at 64 and more.
fn cluster_heat(count: u32) -> vec3f {
    let c = f32(count);
    return saturate(vec3f(c / 4.0, c / 16.0, c / 64.0));
}
