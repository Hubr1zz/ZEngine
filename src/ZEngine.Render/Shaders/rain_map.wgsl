// The rain map (docs/雨淋潮湿.md 第 4 节) as the lighting and the particle simulation read it: per cell of the rain
// projection plane the height of the highest surface and the puddle potential, RAIN_FLOODED where that surface is
// water. The bindings `rain` and `rain_map` are
// declared by the including pass.
// In a streamed world the map has two layers of 160-cell tiles that wrap around in the texture (RainWindow.cs): layer 0
// near the camera, layer 1 with cells rain.window.x times as large for the rest; no puddles there. A tile that is not
// loaded yet counts as sheltered.

struct Rain {
    origin: vec2f,      // projection-plane corner of cell (0, 0)
    cell: f32,          // m
    enabled: u32,
    size: vec2u,        // cells
    tilt: vec2f,        // horizontal drift per metre of fall
    state: vec4f,       // x rain, y surface, z puddle, w seconds since the rain stopped (Weather)
    surface: vec4f,     // x rain.wall, y rain.streaks, z rain.puddle_noise, w rain.puddle_noise_scale
    look: vec4f,        // x rain.puddle_darken, y drop density, z drop radius, w rain.drop_slide
    moisture: vec4f,          // x, y range lo..hi of the standing dampness, z rain.moisture_dry, w rain.moisture_wet strength
    first_cell: vec4i,        // streamed world: lowest covered cell of the near (xy) and far (zw) layer
    tiles: vec4u,             // usable tiles, a bit each: near (xy; its neighbours are loaded too), far (zw)
    window: vec4f,            // x = size of a far cell in near cells, 0 = one map (layer 0) of a whole scene
    ripples: vec4f,           // x rain.ripples light, y strength on wet ground, z radius there (m)
    water: vec4f,             // x rain.water, y how much of a storm there is
}

const RAIN_TILE: i32 = 160;             // cells along a tile (RainWindow.TileCells)
const RAIN_WINDOW: i32 = 1280;          // cells along the window
const RAIN_FLOODED: f32 = -1.0;
const RAIN_SHELTERED: f32 = 1e6;        // height of a cell that is not loaded

// Whether the tile of a layer of the streamed map (counted from the first covered one) is usable.
fn rain_usable(tile: vec2i, layer: u32) -> bool {
    let t = vec2u(tile);
    return ((rain.tiles[layer * 2u + t.y / 4u] >> ((t.y % 4u) * 8u + t.x)) & 1u) != 0u;
}

fn rain_texel(c: vec2i, layer: u32) -> vec2f {
    if (rain.window.x == 0.0) {
        let clamped = clamp(c, vec2i(0), vec2i(rain.size) - 1);
        return textureLoad(rain_map, clamped, 0, 0).xy;
    }
    if (layer == 1u) {
        let tile = vec2i(floor(vec2f(c - rain.first_cell.zw) / f32(RAIN_TILE)));
        let last = RAIN_WINDOW / RAIN_TILE - 1;
        // Beyond the map and in its outermost tiles, which the moving window fills in: open sky, at least 250 m away.
        let at_edge = any(tile <= vec2i(0)) || any(tile >= vec2i(last));
        if (any(tile < vec2i(0)) || any(tile > vec2i(last)) || !rain_usable(tile, 1u)) {
            return vec2f(select(RAIN_SHELTERED, -RAIN_SHELTERED, at_edge), 0.0);
        }
    }
    // Not with %: on a negative i32 it gave wrong cells here (Vulkan).
    return textureLoad(rain_map, c - vec2i(floor(vec2f(c) / f32(RAIN_WINDOW))) * RAIN_WINDOW, layer, 0).xy;
}

// Height of what is above or below a point along the rain, the nearest cell: rain is only found above it. The particles
// ask near the camera, so the change from the near layer to the far one needs no blending here.
fn rain_height(p: vec3f) -> f32 {
    let q = (vec2f(p.x + p.y * rain.tilt.x, p.z + p.y * rain.tilt.y) - rain.origin) / rain.cell;
    let c = vec2i(floor(q));
    if (rain.window.x == 0.0) {
        // Open sky beyond the map of a single scene: rain that follows the camera leaves it.
        if (any(c < vec2i(0)) || any(c >= vec2i(rain.size))) {
            return -RAIN_SHELTERED;
        }
        return rain_texel(c, 0u).x;
    }
    let from_first = c - rain.first_cell.xy;
    if (all(from_first >= vec2i(0)) && all(from_first < vec2i(RAIN_WINDOW)) && rain_usable(from_first / RAIN_TILE, 0u)) {
        return rain_texel(c, 0u).x;
    }
    return rain_texel(vec2i(floor(q / rain.window.x)), 1u).x;
}
