// Real-time probes of a streamed world, last step: the picture's probes = those of the bake + what the lights that differ
// from it give now - what the same lights gave when it was baked. The previous result (probe_in) glides to the current one
// (probe_now), each fading out towards the edge of its box; both hold the grids open (now), closed (as baked), sky (unused)
// and rows (probe_gather.wgsl). Without such lights the textures hold exactly the bake.

@group(0) @binding(8) var<storage, read> probe_in: array<vec4f>;
@group(0) @binding(12) var<storage, read> probe_now: array<vec4f>;
@group(0) @binding(14) var sh_texture: texture_storage_3d<rgba16float, write>;
@group(0) @binding(15) var aux_texture: texture_storage_3d<rgba8unorm, write>;
@group(0) @binding(16) var sh_baked: texture_3d<f32>;
@group(0) @binding(17) var aux_baked: texture_3d<f32>;

// Probes over which a result fades out.
const FADE = 4.0;

fn fade(cell: vec3f, low: vec3f, high: vec3f) -> f32 {
    let inside = min(cell - low, high - cell);
    return clamp(min(inside.x, min(inside.y, inside.z)) / FADE, 0.0, 1.0);
}

// The rays of the bake are others, so a row that lost all its lamps keeps up to this share of what they gave; it would show
// as a strong colour in a room that is dark now.
const ROW_NOISE = 0.1;

// Light of a row that comes, light that goes.
fn change(rows: vec4f, row: f32) -> vec2f {
    return select(vec2f(0.0), rows.yw, rows.xz == vec2f(row));
}

// job.mode = share of the current result, as the bits of a float.
@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    if (id.x >= job.count) {
        return;
    }
    let index = job.first + id.x;
    let cell = probe_cell(index);
    let world = gi.probe_first + vec3i(cell);
    if (any(world < gi.picture_low) || any(world > gi.picture_high)) {
        return;
    }
    let size = textureDimensions(sh_texture);
    let texel = vec3u(world) & (size.xyx - vec3u(1u));
    let layer = vec3u(0u, 0u, size.x);
    let has_closed = size.z > 2u * size.x;
    let share = bitcast<f32>(job.mode);
    let before = (1.0 - share) * fade(vec3f(cell), gi.before_low, gi.before_high);
    let now = share * fade(vec3f(cell), gi.now_low, gi.now_high);

    let baked = textureLoad(sh_baked, texel, 0);
    let aux = textureLoad(aux_baked, texel, 0);
    let count = gi.probe_count;
    var added = probe_in[index] * before + probe_now[index] * now;
    added -= probe_in[count + index] * before + probe_now[count + index] * now;
    if (aux.y == 0.0) {
        added = vec4f(0.0);
    }
    // What a moving thing takes away may have come from the sky, which is mixed in later.
    let sky = textureLoad(sh_baked, texel + layer, 0).x * gi.sky_radiance;
    var open = clamp(baked + added, vec4f(-65000.0), vec4f(65000.0));
    open.x = max(open.x, -sky);
    textureStore(sh_texture, texel, open);
    if (has_closed) {
        var closed = clamp(textureLoad(sh_baked, texel + layer * 2u, 0) + added, vec4f(-65000.0), vec4f(65000.0));
        closed.x = max(closed.x, -sky);
        textureStore(sh_texture, texel + layer * 2u, closed);
    }

    // The secondary row: the one that gives the most of the light, as the bake chooses it.
    let rows_before = probe_in[3u * count + index] * vec4f(1.0, before * probe_in[index].x, 1.0, before * probe_in[count + index].x);
    let rows_now = probe_now[3u * count + index] * vec4f(1.0, now * probe_now[index].x, 1.0, now * probe_now[count + index].x);
    let baked_row = round(aux.z * 255.0);
    let baked_light = aux.w * (baked.x + sky);
    var candidates = array<f32, 3>(baked_row, rows_before.x, rows_now.x);
    var row = baked_row;
    var light = 0.0;
    for (var i = 0u; i < 3u; i++) {
        let candidate = candidates[i];
        let changed = change(rows_before, candidate) + change(rows_now, candidate);
        let own = select(0.0, baked_light, candidate == baked_row) + changed.x - changed.y - ROW_NOISE * max(changed.y - changed.x, 0.0);
        if (own > light) {
            light = own;
            row = candidate;
        }
    }
    var weight = aux.w;
    if (any(added != vec4f(0.0))) {
        weight = clamp(light / max(open.x + sky, 1e-6), 0.0, 1.0);
    } else {
        row = baked_row;
    }
    textureStore(aux_texture, texel, vec4f(aux.xy, row / 255.0, weight));
}
