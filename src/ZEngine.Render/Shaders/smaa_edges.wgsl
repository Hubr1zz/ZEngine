// SMAA pass 1: color edges (left in r, top in g). The picture is linear HDR, so the thresholds compare it in gamma 2.2.
// smaa_common.wgsl is prepended.

@group(0) @binding(0) var picture: texture_2d<f32>;

const THRESHOLD = 0.1;
const LOCAL_CONTRAST = 2.0;

fn pixel(c: vec2i, last: vec2i) -> vec3f {
    return pow(max(textureLoad(picture, clamp(c, vec2i(0), last), 0).rgb, vec3f(0.0)), vec3f(1.0 / 2.2));
}

fn difference(a: vec3f, b: vec3f) -> f32 {
    let t = abs(a - b);
    return max(max(t.r, t.g), t.b);
}

@fragment
fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
    let p = vec2i(frag.xy);
    let last = vec2i(textureDimensions(picture)) - 1;
    let c = pixel(p, last);
    let left = pixel(p - vec2i(1, 0), last);
    let top = pixel(p - vec2i(0, 1), last);
    let delta = vec2f(difference(c, left), difference(c, top));
    var edges = step(vec2f(THRESHOLD), delta);
    if (edges.x + edges.y == 0.0) {
        discard;
    }
    let right_bottom = vec2f(difference(c, pixel(p + vec2i(1, 0), last)), difference(c, pixel(p + vec2i(0, 1), last)));
    let second = vec2f(difference(left, pixel(p - vec2i(2, 0), last)), difference(top, pixel(p - vec2i(0, 2), last)));
    let largest = max(max(delta, right_bottom), second);
    // Local contrast adaptation: a much stronger edge next to this one hides it.
    edges *= step(vec2f(max(largest.x, largest.y)), LOCAL_CONTRAST * delta);
    return vec4f(edges, 0.0, 1.0);
}
