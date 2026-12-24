// Draws the groups of pen strokes (hatch.wgsl) into a repeating tile of 128 x 128 line distances, whenever a setting that
// shapes them changes. A layer is made of columns of different width, each with cells of its own height; every group stays inside its
// own cell, so no group ever covers part of another one of its layer.
// tile rg = lines along v, ba = groups turned to either side by hatch.cross_turn: distance from the middle of the line in
// line distances + HATCH_NEAREST (larger where the line is thinner, 1 = no line), number of the group: 7 random bits, 1 bit = long
// group, 3 bits of the line's own.
// middles rg / ba = from here to the middle of the group in line distances.

@group(0) @binding(0) var<uniform> hatch: Hatch;
@group(0) @binding(1) var tile: texture_storage_2d<rgba16float, write>;
@group(0) @binding(2) var middles: texture_storage_2d<rgba16float, write>;

struct BakeMark {
    line: vec2f,
    middle: vec2f,
}

fn bake_hash(a: u32, b: u32) -> u32 {
    var h = (a * 0x9E3779B1u) ^ (b * 0x85EBCA77u);
    h = (h ^ (h >> 15u)) * 0x2C1B3C6Du;
    h = (h ^ (h >> 12u)) * 0x297A2D39u;
    return h ^ (h >> 15u);
}

// Half the room a group takes: half = its half width and half length, turned by up to angle.
fn bake_room(half: vec2f, angle: f32) -> vec2f {
    let c = cos(angle);
    let s = sin(angle);
    return vec2f(half.x * c + half.y * s, half.x * s + half.y * c) + 0.75;
}

// One column of a layer: the most lines and the greatest length its groups have, and the room of such a group.
struct BakeColumn {
    lines: f32,
    long: f32,         // half of it
    room: vec2f,       // half of it
    scatter: f32,
    stretched: bool,   // hatch.long_share
}

fn bake_column(index: u32, turn: f32, seed: u32) -> BakeColumn {
    let r = unpack4x8unorm(bake_hash(index, seed + 7u));
    // Limits keep a group inside the tile whatever the settings are.
    let lines = min(max(round(mix(hatch.lines_min - 0.49, hatch.lines_max + 0.49, r.x)), 1.0), 60.0);
    // Long groups only lie along the surface, not across it.
    let stretched = turn == 0.0 && r.w < hatch.long_share;
    var long = 0.5 * hatch.stroke_length * (1.0 - 0.6 * hatch.length_random * r.y);
    var scatter = hatch.scatter;
    if (turn != 0.0) {
        long = long * hatch.cross_length;
    }
    if (stretched) {
        scatter = scatter / 3.0;   // a long group that turns needs much more room
        long = min(0.5 * hatch.stroke_length * hatch.long_length * (1.0 - 0.3 * hatch.length_random * r.y), 0.46 * HATCH_TILE_LINES);
    }
    let widest = select(1.0, 1.3, turn != 0.0) * (1.0 + 0.4 * hatch.spacing_random);
    var room = bake_room(vec2f(0.5 * lines * widest + hatch.bend, long), turn + scatter) / sqrt(hatch.group_density);
    if (stretched) {
        room.x = 0.5 * lines + 0.25;   // side by side with the next ones
        // Few of them fit into a column: let them fill it.
        let fill = clamp(HATCH_TILE_LINES / max(round(0.5 * HATCH_TILE_LINES / room.y), 1.0) / (2.0 * room.y), 0.5, 1.3);
        return BakeColumn(lines, long * fill, min(vec2f(room.x, room.y * fill * 0.999), vec2f(0.5 * HATCH_TILE_LINES)), scatter, true);
    }
    return BakeColumn(lines, long, min(room, vec2f(0.5 * HATCH_TILE_LINES)), scatter, false);
}

fn bake_layer(p: vec2f, turn: f32, share: f32, seed: u32) -> BakeMark {
    let blank = BakeMark(vec2f(1.0, 0.0), vec2f(0.0));
    // As many columns as fit, stretched to fill the tile.
    var count = 0u;
    var width = 0.0;
    for (; count < 64u; count = count + 1u) {
        let next = 2.0 * bake_column(count, turn, seed).room.x;
        if (width + next > HATCH_TILE_LINES) {
            break;
        }
        width = width + next;
    }
    let stretch = HATCH_TILE_LINES / width;
    var column = 0u;
    var left = 0.0;
    var form = bake_column(0u, turn, seed);
    while (column + 1u < count && p.x >= left + 2.0 * form.room.x * stretch) {
        left = left + 2.0 * form.room.x * stretch;
        column = column + 1u;
        form = bake_column(column, turn, seed);
    }
    let rows = max(floor(HATCH_TILE_LINES / (2.0 * form.room.y)), 1.0);
    let size = vec2f(2.0 * form.room.x * stretch, HATCH_TILE_LINES / rows);

    let shifted = p.y + unpack4x8unorm(bake_hash(column, seed + 7u)).z * size.y;
    let row = floor(shifted / size.y);
    let from_cell = vec2f(p.x - left, shifted - row * size.y);
    let key = bake_hash(column | (u32(row % rows) << 16u), seed);
    let a = unpack4x8unorm(key);                       // place x and y, angle, rank
    let b = unpack4x8unorm(bake_hash(key, 1u));        // number of lines, length, line distance, bend
    let c = unpack4x8unorm(bake_hash(key, 2u));        // share, side
    if (c.x >= share) {
        return blank;
    }
    var lines = max(form.lines - floor(0.35 * (form.lines - hatch.lines_min + 1.0) * b.x), 1.0);
    var gap = select(1.0, 1.3, turn != 0.0) * (1.0 + 0.4 * hatch.spacing_random * (2.0 * b.z - 1.0));   // crossing lines lie further apart, or both layers run together into grey
    var bend = hatch.bend;
    if (form.stretched) {
        lines = form.lines;
        gap = size.x / (lines + 0.5);
        bend = 0.0;
    }
    let long = form.long * (1.0 - 0.3 * hatch.length_random * b.y);
    let own = (2.0 * a.z - 1.0) * select(form.scatter, 0.0, form.stretched);
    let angle = own + select(turn, -turn, c.y > 0.5);
    let room = bake_room(vec2f(0.5 * lines * gap + bend, long), abs(angle));
    let middle = 0.5 * size + (2.0 * a.xy - 1.0) * max(0.5 * size - room, vec2f(0.0));

    let from_middle = from_cell - middle;
    let across = vec2f(cos(angle), sin(angle));
    let v = dot(from_middle, vec2f(-across.y, across.x)) / long;
    // The lines of a group bend together a little.
    var u = dot(from_middle, across) + (2.0 * b.w - 1.0) * bend * v * v;
    if (form.stretched) {
        u = u + 0.18 * hatch.bend * sin(0.11 * v * long + 6.0 * b.w) + 0.1 * hatch.bend * sin(0.37 * v * long + 40.0 * b.w);   // drawn by hand
    }
    let index = round(u / gap + 0.5 * (lines - 1.0));
    if (index < 0.0 || index >= lines) {
        return blank;
    }
    let line = unpack4x8unorm(bake_hash(u32(index), key)); // length, end, weight, offset
    // Ragged ends: every line has its own length and stops where it likes.
    let reach = 1.0 - select(0.65, 0.4, form.stretched) * hatch.length_random * line.x;
    let t = (v - (1.0 - reach) * (2.0 * line.y - 1.0)) / reach;
    if (t * t >= 1.0) {
        return blank;
    }
    let d = abs(u - (index - 0.5 * (lines - 1.0) + (line.w - 0.5) * 0.5 * hatch.spacing_random) * gap);
    var own_bits = bake_hash(u32(index), key + 5u);
    var taper = sqrt(1.0 - t * t);
    if (form.stretched) {
        // A long line is several strokes one after the other, each with its own number: they come one by one.
        let pen = unpack4x8unorm(own_bits);
        let stroke = hatch.stroke_length * (1.0 + hatch.length_random * (pen.x - 0.3));
        let along = v * long / stroke + 8.0 + pen.y;
        let place = fract(along) * stroke;
        let gap_length = 1.0 + 4.0 * hatch.length_random * pen.z;
        if (place < gap_length) {
            return blank;
        }
        own_bits = bake_hash(u32(floor(along)), own_bits);
        taper = min(taper, sqrt(saturate(min(place - gap_length, stroke - place) / 5.0)));
    }
    let number = f32(((key >> 24u) >> 1u) * 16u + select(0u, 8u, form.stretched) + ((own_bits >> 9u) & 7u));
    let weight = taper * (0.65 + 0.6 * line.z);
    return BakeMark(vec2f(d + 0.15 * (1.0 - weight) + HATCH_NEAREST, number), -from_middle);
}

@compute @workgroup_size(8, 8)
fn cs_main(@builtin(global_invocation_id) id: vec3u) {
    let p = (vec2f(id.xy) + 0.5) * HATCH_TILE_LINES / f32(textureDimensions(tile).x);
    let along = bake_layer(p, 0.0, 1.0, 21u);
    let crossing = bake_layer(p, hatch.cross_turn, hatch.cross_share, 1021u);
    textureStore(tile, id.xy, vec4f(along.line, crossing.line));
    textureStore(middles, id.xy, vec4f(along.middle, crossing.middle));
}
