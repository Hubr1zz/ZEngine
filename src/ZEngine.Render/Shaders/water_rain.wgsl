// Rain on the water (docs/雨淋潮湿.md 6.2), after rain_map.wgsl, in the shader of the surface (water.wgsl). Every drop
// sends out a packet of short waves: a calm middle that grows, a few rings around it, the longest ones inside. Close by
// they tilt the surface; farther away than a ring is wide on the screen, what is left is a restless grain of light and
// dark. A drop falls only where the middle of its rings lies in the open (rain map), so the rings run in under a roof
// from outside but none start there. The number of drops follows the rain.
// WATER_RAINED (WaterPass) is false in the pipeline for dry weather, which then computes exactly what it did without rain.
@group(1) @binding(8) var<uniform> rain: Rain;
@group(1) @binding(9) var rain_map: texture_2d_array<f32>;

const WATER_RAIN_TONE: f32 = 1.6;           // slope of a ring to light and dark
const WATER_RAIN_REACH: f32 = 0.3;          // m the waves of the water may rise above its level in the rain map
const WATER_RAIN_OUTER: f32 = 0.33;         // m/s of the fastest ring

struct WaterRain {
    slope: vec2f,   // of the surface, from the rings
    tone: f32,      // lighter > 0, darker < 0
}

fn water_rain_hash(c: vec2i, k: i32, salt: u32) -> f32 {
    var h = (bitcast<u32>(c.x) * 0x9E3779B1u) ^ (bitcast<u32>(c.y) * 0x85EBCA77u) ^ (bitcast<u32>(k) * 0xC2B2AE3Du) ^ (salt * 0x27D4EB2Fu);
    h = (h ^ (h >> 15u)) * 0x2C1B3C6Du;
    h = (h ^ (h >> 12u)) * 0x297A2D39u;
    h = h ^ (h >> 15u);
    return f32(h & 0xFFFFFFu) / 16777216.0;
}

fn water_rained_on(p: vec3f) -> bool {
    return p.y + WATER_RAIN_REACH > rain_height(p);
}

// Slope away from the middle at distance r (m), t seconds after the drop: capillary waves, whose group speed has a
// minimum of 0.178 m/s, so nothing moves inside of that. Phase of a point source: 4 r^3 / (27 t^2) x density / surface
// tension = 2035 r^3 / t^2 for water. In the first moments a dimple.
fn water_ring(r: f32, t: f32, life: f32) -> f32 {
    let speed = r / max(t, 1e-3);
    let window = smoothstep(0.15, 0.2, speed) * (1.0 - smoothstep(0.22, WATER_RAIN_OUTER, speed));
    let fade = pow(max(1.0 - t / life, 0.0), 1.3) * smoothstep(0.0, 0.06, t);
    let ring = cos(2035.0 * r * r * r / max(t * t, 1e-6)) * window * fade * 0.55;
    let dimple = (r / 0.012) * exp(-(r * r) / 0.00015) * max(1.0 - t / 0.09, 0.0) * 1.2;
    return ring + dimple;
}

// One drop per cell and life at most, in a share `amount` of them. A ring must die within a cell of where it began.
fn water_ring_layer(p: vec3f, shift: vec2f, cell: f32, life: f32, amount: f32, salt: u32) -> vec2f {
    let at = p.xz + shift;
    let base = vec2i(floor(at / cell));
    var slope = vec2f(0.0);
    for (var dy = -1; dy <= 1; dy++) {
        for (var dx = -1; dx <= 1; dx++) {
            let c = base + vec2i(dx, dy);
            let cycle = frame.time / life + water_rain_hash(c, 0, salt);
            let k = i32(floor(cycle));
            let t = fract(cycle) * life;
            let middle = (vec2f(c) + vec2f(water_rain_hash(c, k, salt + 2u), water_rain_hash(c, k, salt + 3u))) * cell;
            let d = at - middle;
            let r = length(d);
            if (r > max(t * WATER_RAIN_OUTER, 0.04) || water_rain_hash(c, k, salt + 1u) > amount || !water_rained_on(vec3f(middle.x - shift.x, p.y, middle.y - shift.y))) {
                continue;
            }
            slope += d / max(r, 1e-4) * water_ring(r, t, life) * (0.5 + 0.8 * water_rain_hash(c, k, salt + 4u));
        }
    }
    return slope;
}

// Specks that flicker, of about three pixels whatever the distance: two sizes blended.
fn water_grain(p: vec2f, foot: f32) -> f32 {
    let level = log2(max(foot, 0.004) * 3.0);
    var sum = 0.0;
    for (var i = 0; i < 2; i++) {
        let l = floor(level) + f32(i);
        let weight = select(1.0 - fract(level), fract(level), i == 1);
        let q = p / exp2(l);
        let c = vec2i(floor(q));
        let cycle = frame.time * 5.0 + water_rain_hash(c, 0, 71u);
        let k = i32(floor(cycle));
        let spot = (1.0 - smoothstep(0.15, 0.5, length(fract(q) - 0.5))) * sin(fract(cycle) * 3.14159);
        sum += weight * spot * (water_rain_hash(c, k, 73u) - 0.55) * step(0.45, water_rain_hash(c, k, 79u));
    }
    return sum;
}

// foot = size of a pixel on the surface (m), view = from the camera to the surface.
fn water_rain(p: vec3f, foot: f32, view: vec3f) -> WaterRain {
    let amount = rain.state.x;
    let near = 1.0 - smoothstep(0.012, 0.05, foot);
    var slope = vec2f(0.0);
    if (foot < 0.15) {
        slope = water_ring_layer(p, vec2f(0.0), 0.28, 0.95, amount * 0.8, 11u);
    }
    if (foot < 0.06) {
        let small = 1.0 - smoothstep(0.03, 0.06, foot);
        slope += water_ring_layer(p, vec2f(3.7, 1.9), 0.17, 0.55, amount * 0.6, 23u) * (0.6 * small);
        slope += water_ring_layer(p, vec2f(1.3, 8.1), 0.1, 0.33, amount * 0.5, 37u) * (0.4 * small);
    }
    slope *= mix(0.35, 1.0, near) * (1.0 - smoothstep(0.1, 0.15, foot)) * rain.water.x;
    var out: WaterRain;
    out.slope = slope;
    let toward = normalize(vec2f(-view.x, -view.z) + vec2f(1e-5, 0.0));
    out.tone = -dot(slope, toward) * WATER_RAIN_TONE;
    // A storm leaves no clear rings close by either.
    let grain = max(smoothstep(0.006, 0.02, foot), rain.water.y * 0.7) * (1.0 - smoothstep(0.08, 0.3, foot) * 0.6);
    if (grain > 0.0 && water_rained_on(p)) {
        out.tone += water_grain(p.xz, foot) * grain * amount * rain.water.x * 0.9;
    }
    out.tone = clamp(out.tone, -0.6, 0.6);
    return out;
}
