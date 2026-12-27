// Heavy rain over the finished picture (docs/雨淋潮湿.md 第 13 节): the picture smeared in strips along the rain, a
// curtain of falling water, a low layer of spray with tufts where drops land, and darkening. The smear and the curtain
// grow with the open air between the camera and the surface (rain map), so what is seen under a roof stays clear.
// The strips are fixed in the world and not on the screen: a view ray is split into its azimuth about the axis of the
// rain (the strip) and its slope along that axis.
struct Storm {
    amount: f32, smear: f32, haze: f32, spray: f32,     // amount 0..1 of the storm, then rain.storm
    color: vec3f, darken: f32,                          // color of the falling water, linear
    time: f32, _pad0: f32, _pad1: f32, _pad2: f32,
}

@group(0) @binding(0) var picture: texture_2d<f32>;
@group(0) @binding(1) var linear_clamp: sampler;
@group(0) @binding(2) var depth: texture_depth_2d;
@group(0) @binding(3) var<uniform> frame: Frame;
@group(0) @binding(4) var<uniform> rain: Rain;
@group(0) @binding(5) var rain_map: texture_2d_array<f32>;
@group(0) @binding(6) var<uniform> storm: Storm;

const FAR: f32 = 45.0;                  // m; rain farther away adds nothing more
const STEPS: i32 = 12;                  // lookups of the rain map along the view ray
const THICK: f32 = 7.0;                 // m of open rain that hold 63 % of the smear
const STRIPS: f32 = 2400.0;             // around the axis, halved and halved again towards it
const OPEN_CELL: f32 = 0.3;             // m between the lookups that soften the edge of the spray
const TAU: f32 = 6.2831853;

@vertex
fn vs_main(@builtin(vertex_index) index: u32) -> @builtin(position) vec4f {
    let uv = vec2f(f32((index << 1u) & 2u), f32(index & 2u));
    return vec4f(uv * 2.0 - 1.0, 0.0, 1.0);
}

fn hash2(p: vec2f) -> f32 {
    var q = fract(vec3f(p.xyx) * vec3f(0.1031, 0.1030, 0.0973));
    q = q + dot(q, q.yzx + 33.33);
    return fract((q.x + q.y) * q.z);
}

fn noise1(x: f32, seed: f32) -> f32 {
    let i = floor(x);
    let f = x - i;
    return mix(hash2(vec2f(i, seed)), hash2(vec2f(i + 1.0, seed)), f * f * (3.0 - 2.0 * f));
}

// The same with x going around: x = 0 and x = period are the same place.
fn noise_ring(x: f32, period: f32, seed: f32) -> f32 {
    let i = floor(x);
    let f = x - i;
    let a = i - floor(i / period) * period;
    let b = i + 1.0 - floor((i + 1.0) / period) * period;
    return mix(hash2(vec2f(a, seed)), hash2(vec2f(b, seed)), f * f * (3.0 - 2.0 * f));
}

fn noise2(p: vec2f) -> f32 {
    let i = floor(p);
    let f = p - i;
    let w = f * f * (3.0 - 2.0 * f);
    return mix(mix(hash2(i), hash2(i + vec2f(1.0, 0.0)), w.x), mix(hash2(i + vec2f(0.0, 1.0)), hash2(i + vec2f(1.0, 1.0)), w.x), w.y);
}

fn ndc_of(px: vec2f) -> vec2f {
    return vec2f(px.x / frame.viewport.x * 2.0 - 1.0, 1.0 - px.y / frame.viewport.y * 2.0);
}

fn at_depth(px: vec2f, z: f32) -> vec3f {
    let h = frame.inv_view_proj_nojitter * vec4f(ndc_of(px), z, 1.0);
    return h.xyz / h.w;
}

fn distance_at(px: vec2f) -> f32 {
    let size = vec2i(frame.viewport);
    let z = textureLoad(depth, clamp(vec2i(px), vec2i(0), size - 1), 0);
    return min(length(at_depth(px, max(z, 1e-6)) - frame.camera_pos), 1e4);
}

fn uv_of(dir: vec3f) -> vec3f {
    let clip = frame.view_proj_nojitter * vec4f(dir, 0.0);
    return vec3f(clip.x / clip.w * 0.5 + 0.5, 0.5 - clip.y / clip.w * 0.5, clip.w);
}

// How open a place on the ground is, 0..1, going over smoothly within half a metre of an edge of a roof. Up to 0.12 m
// under the surface of the rain map counts as on it.
fn open_ground(p: vec3f) -> f32 {
    let g = p.xz / OPEN_CELL;
    let base = floor(g + 0.5);
    let f = g - base;
    let wx = vec3f(0.5 * (0.5 - f.x) * (0.5 - f.x), 0.75 - f.x * f.x, 0.5 * (0.5 + f.x) * (0.5 + f.x));
    let wz = vec3f(0.5 * (0.5 - f.y) * (0.5 - f.y), 0.75 - f.y * f.y, 0.5 * (0.5 + f.y) * (0.5 + f.y));
    var share = 0.0;
    for (var j = 0; j < 3; j = j + 1) {
        for (var i = 0; i < 3; i = i + 1) {
            let at = (base + vec2f(f32(i), f32(j)) - 1.0) * OPEN_CELL;
            share = share + wx[i] * wz[j] * select(0.0, 1.0, p.y - rain_height(vec3f(at.x, p.y, at.y)) > -0.12);
        }
    }
    return share;
}

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
    let s = storm.amount;
    let t = storm.time;
    let px = frag.xy;

    let dir = normalize(at_depth(px, 0.5) - frame.camera_pos);
    let surface = distance_at(px);
    let reach = min(surface, FAR);

    // Rain between the camera and the surface: metres of open air (steps closer together near the camera).
    let ign = fract(52.9829189 * fract(0.06711056 * frag.x + 0.00583715 * frag.y));
    var open = 0.0;
    var before = 0.0;
    for (var i = 0; i < STEPS; i = i + 1) {
        let u = (f32(i) + 1.0) / f32(STEPS);
        let next = reach * u * u;
        let p = frame.camera_pos + dir * mix(before, next, ign);
        open = open + select(0.0, next - before, p.y > rain_height(p));
        before = next;
    }

    // Axis of the rain, leaning a little back and forth in gusts.
    let gust = (vec2f(noise1(t * 0.35, 5.0), noise1(t * 0.35, 6.0)) - 0.5) * 0.12 * s;
    let up = normalize(vec3f(-rain.tilt.x + gust.x, 1.0, -rain.tilt.y + gust.y));
    let side = normalize(cross(up, vec3f(0.0, 0.0, 1.0)));
    let front = cross(side, up);
    let rise = dot(dir, up);
    let flat_dir = dir - up * rise;
    let r = max(length(flat_dir), 1e-3);
    // Straight along the axis there is no azimuth: any will do, but not atan2(0, 0).
    let azimuth = atan2(dot(flat_dir, front), dot(flat_dir, side) + select(0.0, 1e-3, r <= 1e-3));
    let slope = rise / r;
    let steep = 1.0 - smoothstep(0.75, 0.95, abs(rise));

    // Strips: each holds the color found at its top for its whole length and slides down.
    let columns = STRIPS * exp2(floor(log2(max(r, 0.06)) + 0.5));
    let column = floor(azimuth * columns / TAU);
    let group = floor(column / 7.0);
    let h = hash2(vec2f(column, 11.0));
    let hg = hash2(vec2f(group, 12.0));
    let span = mix(0.05, 0.24, 0.5 * h + 0.5 * hg);
    let phase = slope / span + t * mix(2.2, 4.0, h) / span * 0.6 + h * 17.0;
    let part = floor(phase);
    let along = phase - part;
    let roll = hash2(vec2f(column, part));
    let through = 1.0 - exp(-open / THICK);
    let pull = storm.smear * s * through * steep;
    let active_strip = smoothstep(0.0, 0.25, pull * 1.25 - roll);
    // Most strips are dragged down from their top; the others carry what is below them up, so edges bristle both ways.
    let upward = hash2(vec2f(column, part + 31.0)) < 0.4;
    let reach_up = select(1.0 - along, -along * 0.6, upward);
    let source_slope = slope + reach_up * span * min(pull * 1.2, 1.0) * active_strip;
    let flat_unit = flat_dir / r;
    let q = uv_of(flat_unit + up * source_slope);
    var uv = px / frame.viewport;
    if (q.z > 0.0) {
        uv = mix(uv, q.xy, step(1e-4, active_strip));
    }
    var c = textureSampleLevel(picture, linear_clamp, uv, 0.0).rgb;

    c = c * (1.0 - storm.darken * s);

    // Curtain: denser and thinner strips drift past, so it reads as falling water and not as fog.
    // Along the axis the strips run together in one point, so there it is even.
    let around = azimuth / TAU;
    let sheet = mix(0.5, noise_ring(around * 56.0 + t * 0.25, 56.0, 21.0) * 0.6 + noise_ring(around * 195.0 - t * 0.4, 195.0, 22.0) * 0.4, steep);
    let fine = mix(0.55, hash2(vec2f(column, part + 7.0)), steep);
    let density = storm.haze * s * (0.3 + 1.2 * sheet) * (0.45 + 1.1 * fine * fine);
    var veil = 1.0 - exp(-open * density);
    var tuft = 0.0;

    // Spray: a low layer over everything the rain lands on, thicker where a gust hits.
    let hit = frame.camera_pos + dir * max(surface - 0.06, 0.0);
    var landed = 0.0;
    if (surface < FAR) {
        landed = open_ground(hit);
    }
    if (landed > 0.0) {
        let above = hit.y - rain_height(hit);
        let burst = noise2(hit.xz * 0.9 + vec2f(t * 0.9, t * 0.3)) * 0.65 + 0.35 * noise2(hit.xz * 2.7 - vec2f(t * 1.4, 0.0));
        let layer = 0.14 * burst;
        let path = min(layer * exp(-max(above, 0.0) / max(layer, 0.02)) / max(abs(dir.y), 0.12), 1.2);
        veil = 1.0 - (1.0 - veil) * exp(-path * storm.spray * s * landed);
        // Tufts thrown up by the drops: tapering strokes in cells of about 12 x 26 cm at the distance of the ground.
        let near = exp2(floor(log2(max(surface, 1.0)) * 2.0) * 0.5);
        let ring = exp2(floor(log2(r) * 4.0) * 0.25);
        for (var k = 0; k < 2; k = k + 1) {
            let grid = vec2f(azimuth * ring * near / 0.12, slope * ring * near / 0.26) * (1.0 + 0.7 * f32(k)) + f32(k) * 0.37;
            let id = floor(grid);
            let f = grid - id;
            let beat = t * 7.0 + hash2(id + 3.0 * f32(k));
            let live = hash2(id + floor(beat) * 1.7 + 50.0 * f32(k));
            let age = fract(beat);
            let height = mix(0.35, 1.0, fract(live * 57.0)) * sqrt(age) ;
            let lean = (fract(live * 91.0) - 0.5) * 0.5;
            let x = abs(f.x - 0.5 - lean * f.y) * 2.0;
            let width = 0.11 * (1.0 - 0.7 * f.y / max(height, 0.05));
            let broken = step(0.35 * f.y / max(height, 0.05) + 0.12, hash2(vec2f(floor(f.y * 7.0), live * 100.0)));
            let stroke = (1.0 - smoothstep(width * 0.4, width + 0.03, x)) * step(f.y, height) * (1.0 - age) * broken;
            tuft = max(tuft, stroke * step(live, 0.3 * s * landed) * smoothstep(2.0, 5.0, surface) * (1.0 - smoothstep(12.0, 28.0, surface)) * (1.0 - smoothstep(0.5, 0.85, abs(dir.y))));
        }
    }
    c = mix(c, storm.color, clamp(veil, 0.0, 0.96));
    c = mix(c, storm.color * 2.2, tuft * 0.75 * min(storm.spray, 1.0));
    return vec4f(c, 1.0);
}
