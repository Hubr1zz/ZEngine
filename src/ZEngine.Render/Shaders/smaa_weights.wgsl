// SMAA pass 2: finds the ends of each edge (horizontal, vertical, diagonal) and looks the covered areas up.
// smaa_common.wgsl is prepended.

@group(0) @binding(0) var edges_tex: texture_2d<f32>;
@group(0) @binding(1) var area_tex: texture_2d<f32>;
@group(0) @binding(2) var search_tex: texture_2d<f32>;
@group(0) @binding(3) var linear_sampler: sampler;

const MAX_SEARCH_STEPS = 16.0;
const MAX_SEARCH_STEPS_DIAG = 8.0;
const CORNER_ROUNDING = 0.25;
const AREA_MAX_DISTANCE = 16.0;
const AREA_MAX_DISTANCE_DIAG = 20.0;
const AREA_PIXEL = vec2f(1.0 / 160.0, 1.0 / 560.0);
const SEARCH_SIZE = vec2f(66.0, 33.0);
const SEARCH_PACKED_SIZE = vec2f(64.0, 16.0);

var<private> texel: vec2f;

fn edge(uv: vec2f) -> vec2f {
    return textureSampleLevel(edges_tex, linear_sampler, uv, 0.0).rg;
}

// Two binary values out of one bilinear fetch 0.25 texels off.
fn decode_diagonal(e: vec2f) -> vec2f {
    return round(vec2f(e.r * abs(5.0 * e.r - 3.75), e.g));
}

struct DiagonalEnd {
    d: vec2f,   // steps, 1 = still on the edge
    e: vec2f,
}

fn search_diagonal1(uv: vec2f, direction: vec2f) -> DiagonalEnd {
    var coord = vec4f(uv, -1.0, 1.0);
    var e = vec2f(0.0);
    while (coord.z < MAX_SEARCH_STEPS_DIAG - 1.0 && coord.w > 0.9) {
        coord = vec4f(coord.xy + texel * direction, coord.z + 1.0, coord.w);
        e = edge(coord.xy);
        coord.w = dot(e, vec2f(0.5));
    }
    return DiagonalEnd(coord.zw, e);
}

fn search_diagonal2(uv: vec2f, direction: vec2f) -> DiagonalEnd {
    var coord = vec4f(uv.x + 0.25 * texel.x, uv.y, -1.0, 1.0);
    var e = vec2f(0.0);
    while (coord.z < MAX_SEARCH_STEPS_DIAG - 1.0 && coord.w > 0.9) {
        coord = vec4f(coord.xy + texel * direction, coord.z + 1.0, coord.w);
        e = decode_diagonal(edge(coord.xy));
        coord.w = dot(e, vec2f(0.5));
    }
    return DiagonalEnd(coord.zw, e);
}

fn area_diagonal(distance: vec2f, e: vec2f) -> vec2f {
    var uv = AREA_PIXEL * (AREA_MAX_DISTANCE_DIAG * e + distance) + 0.5 * AREA_PIXEL;
    uv.x += 0.5;    // the diagonal areas are the right half of the texture
    return textureSampleLevel(area_tex, linear_sampler, uv, 0.0).rg;
}

fn diagonal_weights(uv: vec2f, e: vec2f) -> vec2f {
    var weights = vec2f(0.0);
    var a = DiagonalEnd(vec2f(0.0), vec2f(0.0));
    if (e.r > 0.0) {
        a = search_diagonal1(uv, vec2f(-1.0, 1.0));
        a.d.x += select(0.0, 1.0, a.e.y > 0.9);
    }
    var b = search_diagonal1(uv, vec2f(1.0, -1.0));
    if (a.d.x + b.d.x > 2.0) {
        let coords = vec4f(-a.d.x + 0.25, a.d.x, b.d.x, -b.d.x - 0.25) * texel.xyxy + uv.xyxy;
        let left = textureSampleLevel(edges_tex, linear_sampler, coords.xy, 0.0, vec2i(-1, 0)).rg;
        let right = textureSampleLevel(edges_tex, linear_sampler, coords.zw, 0.0, vec2i(1, 0)).rg;
        // c.yxwz = decode(left, right)
        let l = decode_diagonal(left);
        let r = decode_diagonal(right);
        var cc = 2.0 * vec2f(l.g, r.g) + vec2f(l.r, r.r);
        cc = select(cc, vec2f(0.0), vec2f(a.d.y, b.d.y) >= vec2f(0.9));
        weights += area_diagonal(vec2f(a.d.x, b.d.x), cc);
    }

    a = search_diagonal2(uv, vec2f(-1.0, -1.0));
    b = DiagonalEnd(vec2f(0.0), vec2f(0.0));
    if (textureSampleLevel(edges_tex, linear_sampler, uv, 0.0, vec2i(1, 0)).r > 0.0) {
        b = search_diagonal2(uv, vec2f(1.0, 1.0));
        b.d.x += select(0.0, 1.0, b.e.y > 0.9);
    }
    if (a.d.x + b.d.x > 2.0) {
        let coords = vec4f(-a.d.x, -a.d.x, b.d.x, b.d.x) * texel.xyxy + uv.xyxy;
        let c_x = textureSampleLevel(edges_tex, linear_sampler, coords.xy, 0.0, vec2i(-1, 0)).g;
        let c_y = textureSampleLevel(edges_tex, linear_sampler, coords.xy, 0.0, vec2i(0, -1)).r;
        let c_zw = textureSampleLevel(edges_tex, linear_sampler, coords.zw, 0.0, vec2i(1, 0)).gr;
        var cc = 2.0 * vec2f(c_x, c_zw.x) + vec2f(c_y, c_zw.y);
        cc = select(cc, vec2f(0.0), vec2f(a.d.y, b.d.y) >= vec2f(0.9));
        weights += area_diagonal(vec2f(a.d.x, b.d.x), cc).gr;
    }
    return weights;
}

fn search_length(e: vec2f, offset: f32) -> f32 {
    let scale = (SEARCH_SIZE * vec2f(0.5, -1.0) + vec2f(-1.0, 1.0)) / SEARCH_PACKED_SIZE;
    let bias = (SEARCH_SIZE * vec2f(offset, 1.0) + vec2f(0.5, -0.5)) / SEARCH_PACKED_SIZE;
    return textureSampleLevel(search_tex, linear_sampler, scale * e + bias, 0.0).r;
}

// Walks two texels at a time along x (horizontal edges) or y, and returns the coordinate of the end.
fn search_x(start: vec2f, end: f32, direction: f32) -> f32 {
    var uv = start;
    var e = vec2f(0.0, 1.0);
    while ((end - uv.x) * direction > 0.0 && e.g > 0.8281 && e.r == 0.0) {
        e = edge(uv);
        uv.x += 2.0 * direction * texel.x;
    }
    let offset = 3.25 - (255.0 / 127.0) * search_length(e, select(0.0, 0.5, direction > 0.0));
    return uv.x - direction * texel.x * offset;
}

fn search_y(start: vec2f, end: f32, direction: f32) -> f32 {
    var uv = start;
    var e = vec2f(1.0, 0.0);
    while ((end - uv.y) * direction > 0.0 && e.r > 0.8281 && e.g == 0.0) {
        e = edge(uv);
        uv.y += 2.0 * direction * texel.y;
    }
    let offset = 3.25 - (255.0 / 127.0) * search_length(e.gr, select(0.0, 0.5, direction > 0.0));
    return uv.y - direction * texel.y * offset;
}

fn area(distance: vec2f, e1: f32, e2: f32) -> vec2f {
    let uv = AREA_PIXEL * (AREA_MAX_DISTANCE * round(4.0 * vec2f(e1, e2)) + distance) + 0.5 * AREA_PIXEL;
    return textureSampleLevel(area_tex, linear_sampler, uv, 0.0).rg;
}

// Less blending at corners.
fn corner_rounding(d: vec2f) -> vec2f {
    let left_right = step(d.xy, d.yx);
    return (1.0 - CORNER_ROUNDING) * left_right / (left_right.x + left_right.y);
}

fn horizontal_corners(weights: vec2f, uv: vec4f, d: vec2f) -> vec2f {
    let rounding = corner_rounding(d);
    var factor = vec2f(1.0);
    factor.x -= rounding.x * textureSampleLevel(edges_tex, linear_sampler, uv.xy, 0.0, vec2i(0, 1)).r;
    factor.x -= rounding.y * textureSampleLevel(edges_tex, linear_sampler, uv.zw, 0.0, vec2i(1, 1)).r;
    factor.y -= rounding.x * textureSampleLevel(edges_tex, linear_sampler, uv.xy, 0.0, vec2i(0, -2)).r;
    factor.y -= rounding.y * textureSampleLevel(edges_tex, linear_sampler, uv.zw, 0.0, vec2i(1, -2)).r;
    return weights * clamp(factor, vec2f(0.0), vec2f(1.0));
}

fn vertical_corners(weights: vec2f, uv: vec4f, d: vec2f) -> vec2f {
    let rounding = corner_rounding(d);
    var factor = vec2f(1.0);
    factor.x -= rounding.x * textureSampleLevel(edges_tex, linear_sampler, uv.xy, 0.0, vec2i(1, 0)).g;
    factor.x -= rounding.y * textureSampleLevel(edges_tex, linear_sampler, uv.zw, 0.0, vec2i(1, 1)).g;
    factor.y -= rounding.x * textureSampleLevel(edges_tex, linear_sampler, uv.xy, 0.0, vec2i(-2, 0)).g;
    factor.y -= rounding.y * textureSampleLevel(edges_tex, linear_sampler, uv.zw, 0.0, vec2i(-2, 1)).g;
    return weights * clamp(factor, vec2f(0.0), vec2f(1.0));
}

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
    var e = textureLoad(edges_tex, vec2i(frag.xy), 0).rg;
    if (e.r + e.g == 0.0) {
        return vec4f(0.0);
    }
    let size = vec2f(textureDimensions(edges_tex));
    texel = 1.0 / size;
    let uv = frag.xy * texel;
    let offset0 = texel.xyxy * vec4f(-0.25, -0.125, 1.25, -0.125) + uv.xyxy;
    let offset1 = texel.xyxy * vec4f(-0.125, -0.25, -0.125, 1.25) + uv.xyxy;
    let ends = texel.xxyy * vec4f(-2.0, 2.0, -2.0, 2.0) * MAX_SEARCH_STEPS + vec4f(offset0.xz, offset1.yw);
    var weights = vec4f(0.0);

    if (e.g > 0.0) {
        // Diagonals have both edges, so looking for them on one of the two is enough; they win over straight ones.
        let diagonal = diagonal_weights(uv, e);
        if (diagonal.x + diagonal.y == 0.0) {
            let left = search_x(offset0.xy, ends.x, -1.0);
            let right = search_x(offset0.zw, ends.y, 1.0);
            let e1 = edge(vec2f(left, offset1.y)).r;
            let e2 = textureSampleLevel(edges_tex, linear_sampler, vec2f(right, offset1.y), 0.0, vec2i(1, 0)).r;
            let d = abs(round(size.x * vec2f(left, right) - frag.xx));
            let straight = area(sqrt(d), e1, e2);
            weights = vec4f(horizontal_corners(straight, vec4f(left, uv.y, right, uv.y), d), 0.0, 0.0);
        } else {
            weights = vec4f(diagonal, 0.0, 0.0);
            e.r = 0.0;
        }
    }
    if (e.r > 0.0) {
        let top = search_y(offset1.xy, ends.z, -1.0);
        let bottom = search_y(offset1.zw, ends.w, 1.0);
        let e1 = edge(vec2f(offset0.x, top)).g;
        let e2 = textureSampleLevel(edges_tex, linear_sampler, vec2f(offset0.x, bottom), 0.0, vec2i(0, 1)).g;
        let d = abs(round(size.y * vec2f(top, bottom) - frag.yy));
        let straight = area(sqrt(d), e1, e2);
        weights = vec4f(weights.xy, vertical_corners(straight, vec4f(uv.x, top, uv.x, bottom), d));
    }
    return weights;
}
