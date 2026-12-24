// Real-time probes, step 2: the light every surfel gives off (VoxelGi.cs); voxel_light_scene.wgsl or voxel_light_window.wgsl
// follows. Lights as in ProbeBaker.DirectLight, their shadows by rays through the voxels; light from the probes as in
// ProbeBaker.SampleIrradiance.

// Radiance a surfel gives off, packed by the two.
@group(0) @binding(5) var<storage, read_write> surfel_light: array<vec4u>;
// Per probe the walls of ProbeVolume.Walls, bit 31 = valid.
@group(0) @binding(6) var<storage, read> probe_info: array<u32>;
@group(0) @binding(8) var<storage, read> probe_in: array<vec4f>;

const INDIRECT_OFFSET = 0.3;
const PROBE_HIDDEN = 1e-9;
const PROBE_WALLED = 1e-5;
const PROBE_FRONT = 0.1;
const PROBE_VIEW_BIAS = 0.01;

fn irradiance(sh: vec4f, n: vec3f) -> f32 {
    let mean = sh.x * SH_Y0;
    if (mean <= 0.0) {
        return 0.0;
    }
    var linear = sh.yzw * SH_Y1;
    let limit = 1.5 * mean;
    let size = length(linear);
    if (size > limit) {
        linear *= limit / size;
    }
    return max(PI * mean + 2.0 * PI / 3.0 * dot(linear, n), 0.0);
}

// ProbeVolume.HiddenCorners.
fn hidden_corners(base: vec3u, g: vec3f) -> u32 {
    var hidden = 0u;
    var free = vec3u(0u);
    for (var c = 0u; c < 8u; c++) {
        let offset = vec3u(c & 1u, (c >> 1u) & 1u, c >> 2u);
        let coord = min(base + offset, gi.probe_dims - vec3u(1u));
        let sight = (vec3u(probe_info[probe_place(coord)]) >> (vec3u(0u, 10u, 20u) + offset * 5u)) & vec3u(31u);
        let is_free = sight == vec3u(31u);
        free |= select(vec3u(0u), vec3u(1u), is_free) << vec3u(c);
        if (any(!is_free & (abs(g - vec3f(coord)) * 30.0 > vec3f(sight) + 0.001))) {
            hidden |= 1u << c;
        }
    }
    let walled = hidden << 8u;
    for (var i = 0; i < 2; i++) {
        let near_x = (((hidden & 0x55u) << 1u) | ((hidden >> 1u) & 0x55u)) & free.x;
        let near_y = (((hidden & 0x33u) << 2u) | ((hidden >> 2u) & 0x33u)) & free.y;
        let near_z = (((hidden & 0x0Fu) << 4u) | ((hidden >> 4u) & 0x0Fu)) & free.z;
        hidden |= (near_x & near_y) | (near_y & near_z) | (near_x & near_z);
    }
    return hidden | walled;
}

// Inside a moving thing (probe_gather_window.wgsl).
fn is_covered(index: u32) -> bool {
    return gi.is_delta != 0u && probe_in[ALL_SKY * gi.probe_count + index].x > 0.5;
}

struct Corners {
    index: array<u32, 8>,
    weight: array<f32, 8>, // 1 in all, or all 0 without a probe in sight
};

// The probes around a surface. A surfel keeps one value for all rays that see it, so the lookup is shifted along its
// normal where the bake shifts towards the ray.
fn corners_at(p: vec3f, n: vec3f) -> Corners {
    let last = vec3f(gi.probe_dims - vec3u(1u));
    let g = clamp((p + n * INDIRECT_OFFSET - gi.probe_origin) / gi.probe_spacing + n * PROBE_VIEW_BIAS, vec3f(0.0), last);
    let base = min(vec3u(floor(g)), max(gi.probe_dims, vec3u(2u)) - vec3u(2u));
    let f = clamp(g - vec3f(base), vec3f(0.0), vec3f(1.0));
    let hidden = hidden_corners(base, g);
    var corners: Corners;
    var total = 0.0;
    for (var c = 0u; c < 8u; c++) {
        let offset = vec3u(c & 1u, (c >> 1u) & 1u, c >> 2u);
        let coord = min(base + offset, gi.probe_dims - vec3u(1u));
        let index = probe_place(coord);
        let tri = mix(vec3f(1.0) - f, f, vec3f(offset));
        var w = tri.x * tri.y * tri.z;
        if (w <= 0.0 || (probe_info[index] >> 31u) == 0u || is_covered(index)) {
            continue;
        }
        let height = dot(gi.probe_origin + vec3f(coord) * gi.probe_spacing - p, n) / gi.probe_spacing;
        w *= max(smoothstep(0.0, PROBE_FRONT, height), PROBE_HIDDEN);
        if (((hidden >> c) & 1u) != 0u) {
            w *= PROBE_HIDDEN;
        }
        if (((hidden >> (c + 8u)) & 1u) != 0u) {
            w *= PROBE_WALLED;
        }
        corners.index[c] = index;
        corners.weight[c] = w;
        total += w;
    }
    for (var c = 0u; c < 8u; c++) {
        corners.weight[c] = select(corners.weight[c] / total, 0.0, total < 1e-8);
    }
    return corners;
}

// Irradiance from the probes: louver open, closed, sky.
fn bounced(corners: Corners, n: vec3f, states: vec3u) -> vec3f {
    var open = vec4f(0.0);
    var closed = vec4f(0.0);
    var sky = vec4f(0.0);
    for (var c = 0u; c < 8u; c++) {
        let index = corners.index[c];
        let w = corners.weight[c];
        if (w <= 0.0) {
            continue;
        }
        open += probe_in[states.x * gi.probe_count + index] * w;
        closed += probe_in[states.y * gi.probe_count + index] * w;
        sky += probe_in[states.z * gi.probe_count + index] * w;
    }
    return vec3f(irradiance(open, n), irradiance(closed, n), irradiance(sky, n));
}

fn bounced_in_round(round: u32, p: vec3f, n: vec3f) -> vec3f {
    if (round == 1u) {
        return bounced(corners_at(p, n), n, vec3u(FIRST_OPEN, FIRST_CLOSED, FIRST_SKY));
    }
    if (round == 2u) {
        return bounced(corners_at(p, n), n, vec3u(ALL_OPEN, ALL_CLOSED, ALL_SKY));
    }
    return vec3f(0.0);
}

// What a light would give a surface without a shadow.
fn arrival(light: GiLight, p: vec3f, n: vec3f) -> Arrival {
    var a = arrival_in_air(light, p, 0.0);
    a.irradiance = max(a.irradiance * dot(n, a.direction), 0.0);
    return a;
}
