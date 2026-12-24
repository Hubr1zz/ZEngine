// Geometry pass half of the pen strokes (hatch.wgsl): reads the tile of hatch_bake.wgsl at the surface's texture coordinates.
// The lines keep hatch.spacing_px apart on screen (hatch.far_spacing times that far away): their distance doubles per octave,
// between two octaves the groups of one go while those of the other come.
// Whatever decides about a group is taken in the middle of the group, so that all its pixels agree.

fn hatch_hash(a: i32, b: i32, c: i32) -> u32 {
    var h = (bitcast<u32>(a) * 0x9E3779B1u) ^ (bitcast<u32>(b) * 0x85EBCA77u) ^ (bitcast<u32>(c) * 0xC2B2AE3Du);
    h = (h ^ (h >> 15u)) * 0x2C1B3C6Du;
    return h ^ (h >> 13u);
}

fn hatch_noise(p: vec2f, seed: i32) -> f32 {
    let i = vec2i(floor(p));
    let f = fract(p);
    let w = f * f * (3.0 - 2.0 * f);
    let corners = vec4f(vec4u(hatch_hash(i.x, i.y, seed), hatch_hash(i.x + 1, i.y, seed), hatch_hash(i.x, i.y + 1, seed), hatch_hash(i.x + 1, i.y + 1, seed)) & vec4u(0xFFFFu)) / 65535.0;
    let rows = mix(corners.xz, corners.yw, w.x);
    return mix(rows.x, rows.y, w.y);
}

// Whether a line is there, at a place along it (in line distances), if ink is the share of its length that is left: a pen too
// light for a whole line leaves dashes of uneven length. They lie on the surface, so they move with it.
fn hatch_dash(along: f32, line: i32, ink: f32) -> f32 {
    if (ink >= 1.0) {
        return 1.0;
    }
    let value = 0.65 * hatch_noise(vec2f(along / 11.0, f32(line) + 0.5), 31) + 0.35 * hatch_noise(vec2f(along / 3.0, f32(line) + 0.5), 32);
    let level = smoothstep(0.15, 0.85, value);   // about evenly spread
    return mix(0.2 * ink, 1.0, smoothstep(-0.1, 0.1, ink - level));   // a trace of ink stays in the gaps
}

// The high bytes of gbuffer.material rgb. uv in texture repeats (2 m by convention), dx / dy = its change per pixel, world_dx /
// world_dy = that of the place, n = surface normal, coord = pixel.
fn hatch_pattern(uv: vec2f, dx: vec2f, dy: vec2f, world: vec3f, world_dx: vec3f, world_dy: vec3f, n: vec3f, coord: vec2i) -> vec3u {
    let dist = length(world - frame.camera_pos);
    let det = dx.x * dy.y - dx.y * dy.x;
    if (hatch.strength <= 0.0 || dist >= hatch.fade_far || det == 0.0) {
        return vec3u(0u);
    }
    let across = dx.x * dx.x + dy.x * dy.x;
    let along = dx.y * dx.y + dy.y * dy.y;
    // Mostly the change across the lines, so that seen at a grazing angle they do not become a grey area.
    let footprint = clamp(sqrt(max(across, 0.12 * along)), 1e-7, 100.0);
    let per_pixel = max(sqrt(vec2f(across, mix(along, across, hatch.cross_cos2))), vec2f(1e-7));
    let nearness = hatch_nearness(dist);
    // Lines keep their own width, however fine. Near ones finer than hatch.break_width break up; far away they become whole
    // again and only faint. Crossing lines, finer still, break up no more than the others.
    let width = hatch.width_px * mix(hatch.far_width, 1.0, nearness);
    let half_width = 0.5 * width * vec2f(1.0, hatch.cross_width);
    let ink = width / max(width, hatch.break_width * nearness);
    // Line distance in octaves above hatch.base_spacing.
    let lod = log2(hatch.spacing_px * mix(hatch.far_spacing, 1.0, nearness) * footprint / (0.5 * hatch.base_spacing));
    let level = max(floor(lod), 0.0);
    // Most pixels lie on no line and leave here.
    var sizes: array<f32, 2>;
    var places: array<vec2f, 2>;
    var marks: array<vec4f, 2>;
    var covers: array<vec2f, 2>;
    for (var octave = 0; octave < 2; octave = octave + 1) {
        let own_level = level + f32(octave);
        let size = 0.5 * hatch.base_spacing * exp2(own_level);
        let at = uv / (size * HATCH_TILE_LINES) + own_level * vec2f(0.37, 0.61);
        let mark = textureSampleLevel(hatch_tile, material_sampler, at, 0.0);
        let d = max(mark.xz - HATCH_NEAREST, vec2f(0.0)) * size / per_pixel;   // pixels from the middle of the line
        sizes[octave] = size;
        places[octave] = at;
        marks[octave] = mark;
        covers[octave] = clamp(min(d + 0.5, half_width) - max(d - 0.5, -half_width), vec2f(0.0), vec2f(1.0)) * vec2f(mark.xz < vec2f(0.99));
    }
    if (max(max(covers[0].x, covers[0].y), max(covers[1].x, covers[1].y)) < 0.02) {
        return vec3u(0u);
    }
    // Change of the place per texture coordinate: the same all over a flat face.
    let along_u = (world_dx * dy.y - world_dy * dx.y) / det;
    let along_v = (world_dy * dx.x - world_dx * dy.x) / det;

    var best = 0.0;
    var cover = 0.0;
    var needs = 1.0;
    var middle = vec3f(0.0);
    var long = false;
    for (var octave = 0; octave < 2; octave = octave + 1) {
        let own_level = level + f32(octave);
        var cover_here = covers[octave];
        if (max(cover_here.x, cover_here.y) < 0.02) {
            continue;
        }
        let size = sizes[octave];
        let at = places[octave];
        let mark = marks[octave];
        let along_line = vec2f(uv.y, uv.x / sqrt(1.0 - hatch.cross_cos2)) / size;
        let middles = textureSampleLevel(hatch_middles, material_sampler, at, 0.0);
        for (var layer = 0; layer < 2; layer = layer + 1) {
            if (cover_here[layer] < 0.02) {
                continue;
            }
            cover_here[layer] = cover_here[layer] * hatch_dash(along_line[layer], i32(round(mark[2 * layer + 1])) + 4096 * layer, ink);
            if (cover_here[layer] < 0.02) {
                continue;
            }
            let away = select(middles.xy, middles.zw, layer == 1);
            // Another random number for every repeat of the tile, so that the repeat does not show.
            let repeat = vec2i(floor(at + away / HATCH_TILE_LINES));
            let number = u32(round(mark[2 * layer + 1]));
            let random = hatch_hash(repeat.x, repeat.y, i32(number >> 3u) + 256 * layer + 512 * i32(own_level));
            let uv_middle = uv + away * size;
            var step = along_u * (away.x * size) + along_v * (away.y * size);
            step = step * min(1.0, 0.3 * dist / max(length(step), 1e-6));   // broken texture coordinates
            let to_middle = world + step - frame.camera_pos;
            let dist_middle = length(to_middle);

            // Is it this octave's turn? The groups, or the lines of a long one, come one by one over the middle of the range between two octaves.
            let offset = max(lod + log2(dist_middle / dist), 0.0) - own_level;
            let come = smoothstep(0.35, 0.65, offset + 1.0);
            let go = smoothstep(0.35, 0.65, offset);
            let own_long = (number & 8u) != 0u;
            var turn = f32(random & 0xFFFFu) / 65536.0;
            if (own_long) {
                turn = fract(turn + f32(number & 7u) * 0.618034);   // line by line, or whole stretches would stay empty
            }
            if (turn >= come || turn < go) {
                continue;
            }
            // Slow noise leaves areas blank and lets groups gather in others; surfaces seen from the side keep few groups.
            let blank_at = select(uv_middle * vec2f(2.9, 1.9), uv * vec2f(1.3, 0.8), own_long);
            let room = 1.0 - hatch.blank * smoothstep(0.35, 0.75, hatch_noise(blank_at, 11));
            let facing = smoothstep(hatch.graze_end, hatch.graze_start, abs(dot(n, to_middle)) / dist_middle);
            let keep = room * facing;
            if (keep < 0.02) {
                continue;
            }
            var rank = f32(random >> 16u) / 65535.0;
            if (own_long) {
                rank = mix(rank, f32(number & 7u) / 7.0, 0.6);   // its lines come one by one and break off at different places
            }
            var need = 1.0 - rank * keep;
            if (layer == 1) {
                need = mix(hatch.cross, 1.0, need);
            }
            // Where lines lie on top of each other the one that comes with less shade is kept: if the other one is drawn, so is it.
            let value = select(cover_here[layer], 2.0 - need, cover_here[layer] > 0.4);
            if (value > best) {
                best = value;
                cover = cover_here[layer];
                needs = need;
                long = own_long;
                middle = world + step;
            }
        }
    }
    if (best <= 0.0) {
        return vec3u(0u);
    }
    let clip = frame.view_proj * vec4f(middle, 1.0);
    var pixel = vec2f(coord);
    if (clip.w > 1e-4) {
        pixel = clamp(vec2f(clip.x / clip.w * 0.5 + 0.5, 0.5 - clip.y / clip.w * 0.5) * frame.viewport, vec2f(0.0), frame.viewport - 1.0);
    }
    return hatch_pack(cover, needs, long, pixel, coord);
}
