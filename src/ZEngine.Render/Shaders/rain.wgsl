// Rain wetness (docs/雨淋潮湿.md): surface wetness from the rain map, facing and the weather state; puddles on flat open
// ground; procedural droplets. Everything here only feeds the two D23 hooks of lighting.wgsl (wet_darkening on 受光位置
// and the main light sheen), so the palette keeps deciding the color (D21). With rain.enabled = 0 rain_surface returns
// the material wetness, no extra darkening and the G-buffer normal, and lighting is bit-identical to no rain.
// The scene's moisture field (MoistureData, the same texture the material mask reads) is the permanent part of the same
// wetness: it raises the base wetness (rain.moisture_wet) and slows the drying after rain (rain.moisture_dry). With the
// defaults (strength 0, factor 1) or without a field both terms vanish exactly.
// Prepended after wetness.wgsl, rain_map.wgsl and moisture.wgsl by LightingPass; the bindings `rain`, `rain_map`,
// `moisture`, `moisture_field` and `moisture_sampler`
// are declared by LightingPass.

struct RainSurface {
    wet: f32,           // wetness fed to wet_darkening and wet_sheen (>= material wetness)
    light: f32,         // extra factor on 受光位置: < 1 puddles and droplet rims, > 1 the bright core of a droplet, both sides of a ripple
    sheen_n: vec3f,     // normal of the wet sheen (flat up in puddles; rippled while it rains)
    drop_n: vec3f,      // droplet normal (valid where drop > 0)
    drop: f32,          // droplet coverage 0..1
    drop_uv: vec2f,     // position inside the droplet, unit disc in the tangent frame (y = up the surface)
    rain_wet: f32,      // debug: the rain share of the wetness
    puddle: f32,        // debug: puddle coverage
    field: f32,         // the moisture field here, 0 without one
}

const RAIN_FAR_FADE: f32 = 8.0;         // m over which the near layer gives way to the far one, puddles over twice that

const RAIN_DROP_CELL: f32 = 0.1;        // m, at most one droplet per cell
const RAIN_DROP_FADE_START: f32 = 12.0; // m from the camera
const RAIN_DROP_FADE_LENGTH: f32 = 8.0;
const RAIN_RIPPLE_CELL: f32 = 0.25;     // m
const RAIN_RIPPLE_PERIOD: f32 = 0.8;    // s
const RAIN_RIPPLE_RADIUS: f32 = 0.12;   // m reached at the end of a ripple
const RAIN_RIPPLE_WIDTH: f32 = 0.012;   // m, half a wave
const RAIN_RIPPLE_FADE_START: f32 = 6.0;    // m from the camera, for their light and dark sides
const RAIN_RIPPLE_FADE_LENGTH: f32 = 8.0;

fn rain_pcg(v: u32) -> u32 {
    let state = v * 747796405u + 2891336453u;
    let word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

// Hash of an integer cell and a salt to [0, 1).
fn rain_hash(c: vec2i, salt: u32) -> f32 {
    let h = rain_pcg(bitcast<u32>(c.x) ^ rain_pcg(bitcast<u32>(c.y) ^ rain_pcg(salt)));
    return f32(h >> 8u) / 16777216.0;
}

// Smooth value noise on a 2D lattice, 0..1.
fn rain_noise(p: vec2f, salt: u32) -> f32 {
    let i = vec2i(floor(p));
    let f = fract(p);
    let u = f * f * (3.0 - 2.0 * f);
    let a = rain_hash(i, salt);
    let b = rain_hash(i + vec2i(1, 0), salt);
    let c = rain_hash(i + vec2i(0, 1), salt);
    let d = rain_hash(i + vec2i(1, 1), salt);
    return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
}

// Layer for a point (x) and the share of its puddles that stays (y): the near layer inside its window, dithered over
// to the far one before the border.
fn rain_layer(p: vec3f) -> vec2f {
    if (rain.window.x == 0.0) {
        return vec2f(0.0, 1.0);
    }
    let q = vec2f(p.x + p.y * rain.tilt.x, p.z + p.y * rain.tilt.y) / rain.cell;
    let from_first = q - vec2f(rain.first_cell.xy);
    let inside = min(from_first, vec2f(f32(RAIN_WINDOW)) - from_first);
    let border = min(inside.x, inside.y) * rain.cell;
    if (border < 1.0 + pixel_noise * RAIN_FAR_FADE || !rain_usable(vec2i(from_first) / RAIN_TILE, 0u)) {
        return vec2f(1.0, 0.0);
    }
    return vec2f(0.0, saturate((border - 1.0 - RAIN_FAR_FADE) / RAIN_FAR_FADE));
}

// x = exposure 0..1 (3x3 cells, soft edge), y = puddle potential (bilinear), z = 1 on a bed under water. The point is pushed 1.5 cells out along the
// horizontal normal, so a wall samples the ground in front of it instead of the roof top it belongs to.
fn rain_exposure(p: vec3f, n: vec3f) -> vec3f {
    let choice = rain_layer(p);
    let layer = u32(choice.x);
    let cell = select(rain.cell, rain.cell * rain.window.x, layer == 1u);
    let side = vec3f(n.x, 0.0, n.z) * (1.5 * cell);
    let s = p + side;
    let q = (vec2f(s.x + s.y * rain.tilt.x, s.z + s.y * rain.tilt.y) - rain.origin) / cell;
    let base = vec2i(floor(q));
    let bias = 1.5 * cell;
    let soft = 2.0 * cell;
    var exposed = 0.0;
    for (var dy = -1; dy <= 1; dy++) {
        for (var dx = -1; dx <= 1; dx++) {
            let h = rain_texel(base + vec2i(dx, dy), layer).x;
            exposed += saturate((s.y - h + bias) / soft);
        }
    }
    let g = q - 0.5;
    let g0 = vec2i(floor(g));
    let f = fract(g);
    let pa = mix(max(rain_texel(g0, layer).y, 0.0), max(rain_texel(g0 + vec2i(1, 0), layer).y, 0.0), f.x);
    let pb = mix(max(rain_texel(g0 + vec2i(0, 1), layer).y, 0.0), max(rain_texel(g0 + vec2i(1, 1), layer).y, 0.0), f.x);
    let own = rain_texel(base, layer);
    return vec3f(exposed / 9.0, mix(pa, pb, f.y) * choice.y, select(0.0, 1.0, own.y == RAIN_FLOODED && p.y < own.x));
}

// How much rain a surface of this facing catches: up 1, walls rain.wall with run-off streaks, down 0.
fn rain_facing(p: vec3f, n: vec3f) -> f32 {
    let up = smoothstep(0.3, 0.7, n.y);
    let along = dot(p.xz, normalize(vec2f(-n.z, n.x) + vec2f(1e-5, 0.0)));
    let streak = rain_noise(vec2f(along * 7.0, p.y * 0.6), 11u);
    let wall = rain.surface.x * mix(1.0, 0.3 + 1.4 * streak, rain.surface.y);
    let down = saturate(1.0 + n.y / 0.2);
    return mix(wall * down, 1.0, up);
}

// Rings spreading while it rains, one per cell and cycle: a normal offset (xz) and the light of their slopes (z, a bright
// and a dark line side by side), summed over the 3x3 cells around p. Every cell is a drop of its own: the falling
// streaks are far fewer than the drops of a real rain.
fn rain_ripples(p: vec3f, cell: f32, radius: f32, width: f32, salt: u32) -> vec3f {
    if (rain.state.x <= 0.0) {
        return vec3f(0.0);
    }
    let g = p.xz / cell;
    let base = vec2i(floor(g));
    var offset = vec3f(0.0);
    for (var dy = -1; dy <= 1; dy++) {
        for (var dx = -1; dx <= 1; dx++) {
            let c = base + vec2i(dx, dy);
            let cycle = frame.time / RAIN_RIPPLE_PERIOD + rain_hash(c, salt);
            let k = vec2i(i32(floor(cycle)), 0);
            // A new random spot and existence draw every cycle; more rain, more ripples.
            if (rain_hash(c + k * 131, salt + 1u) > rain.state.x) {
                continue;
            }
            let center = (vec2f(c) + vec2f(rain_hash(c + k * 131, salt + 2u), rain_hash(c + k * 131, salt + 3u))) * cell;
            let t = fract(cycle);
            let d = p.xz - center;
            let dist = length(d);
            let ring = (dist - t * radius) / width;
            let slope = ring * exp(-ring * ring) * (1.0 - t);
            offset += vec3f(d / max(dist, 1e-4) * slope, -slope);
        }
    }
    return offset;
}

// Procedural droplet: hemisphere normal (xyz, world), coverage (w) and the unit-disc position inside the drop. Walls let a droplet slide down
// one cell now and then (rain.drop_slide share of the time) and search one cell further up for it.
fn rain_droplet(p: vec3f, n: vec3f, amount: f32, inside: ptr<function, vec2f>) -> vec4f {
    var tangent = vec3f(1.0, 0.0, 0.0);
    var bitangent = vec3f(0.0, 0.0, 1.0);
    var on_wall = false;
    if (abs(n.y) < 0.7) {
        tangent = normalize(vec3f(-n.z, 0.0, n.x) + vec3f(1e-5, 0.0, 0.0));
        bitangent = vec3f(0.0, 1.0, 0.0);
        on_wall = true;
    }
    let uv = vec2f(dot(p, tangent), dot(p, bitangent)) / RAIN_DROP_CELL;
    let base = vec2i(floor(uv));
    var best = vec4f(0.0);
    let top = select(1, 2, on_wall);
    for (var dy = -1; dy <= top; dy++) {
        for (var dx = -1; dx <= 1; dx++) {
            let c = base + vec2i(dx, dy);
            if (rain_hash(c, 31u) >= rain.look.y * amount) {
                continue;
            }
            var center = vec2f(c) + vec2f(0.2 + 0.6 * rain_hash(c, 32u), 0.2 + 0.6 * rain_hash(c, 33u));
            let radius = rain.look.z / RAIN_DROP_CELL * (0.5 + 0.5 * rain_hash(c, 34u));
            if (on_wall && rain.look.w > 0.0) {
                let phase = fract(frame.time * 0.1 + rain_hash(c, 35u));
                center.y -= 1.5 * smoothstep(1.0 - rain.look.w, 1.0, phase);
            }
            let d = (uv - center) / radius;
            let r2 = dot(d, d);
            if (r2 < 1.0 && best.w == 0.0) {
                let local = vec3f(d.x, d.y, sqrt(1.0 - r2));
                let world_n = normalize(tangent * local.x + bitangent * local.y + n * local.z);
                best = vec4f(world_n, 1.0);
                *inside = d;
            }
        }
    }
    return best;
}

// Volume cues of a droplet as a factor on 受光位置, so they stay palette colors (D21): the outer ring darker (refraction
// and contact shadow), a soft bright core toward the sky side (the lens gathers light) and a fainter crescent on the
// lower side (caustic on the surface under the drop).
fn rain_drop_light(d: vec2f, coverage: f32) -> f32 {
    if (coverage <= 0.0) {
        return 1.0;
    }
    let r2 = dot(d, d);
    let rim = smoothstep(0.55, 0.95, r2);
    let core = exp(-dot(d - vec2f(-0.25, 0.3), d - vec2f(-0.25, 0.3)) * 10.0);
    let caustic = exp(-dot(d - vec2f(0.2, -0.45), d - vec2f(0.2, -0.45)) * 18.0);
    return mix(1.0, 1.0 - 0.45 * rim + 0.7 * core + 0.35 * caustic, coverage);
}

fn rain_surface(p: vec3f, n: vec3f, material_wetness: f32, rain_dry: f32) -> RainSurface {
    var s = RainSurface(material_wetness, 1.0, n, n, 0.0, vec2f(0.0), 0.0, 0.0, 0.0);
    s.field = moisture_sample(moisture, moisture_field, moisture_sampler, p);
    let base_wet = max(material_wetness, rain.moisture.w * smoothstep(rain.moisture.x, rain.moisture.y, s.field));
    s.wet = base_wet;
    if (rain.enabled == 0u) {
        return s;
    }
    let e = rain_exposure(p, n);
    let dry = rain_dry * (1.0 + (rain.moisture.z - 1.0) * s.field);
    let surface_water = pow(max(rain.state.y, 0.0), max(dry, 0.01));
    s.rain_wet = e.x * rain_facing(p, n) * surface_water;
    s.wet = max(base_wet, s.rain_wet);

    let camera_distance = distance(p, frame.camera_pos);
    let ripple_fade = saturate(1.0 - (camera_distance - RAIN_RIPPLE_FADE_START) / RAIN_RIPPLE_FADE_LENGTH);

    // The rain ends at the water: no puddles, ripples and droplets on the bed.
    if (e.z > 0.0) {
        return s;
    }

    // Puddles: grow from the most potential (low, flat, author mask) as the level rises, flat open ground only.
    let level = rain.state.z;
    let mask = e.y + (rain_noise(p.xz / rain.surface.w, 41u) - 0.5) * rain.surface.z;
    s.puddle = smoothstep(1.0 - 0.55 * level, 1.08 - 0.55 * level, mask) * saturate(level * 20.0) * smoothstep(0.9, 0.97, n.y) * e.x;
    if (s.puddle > 0.0) {
        s.wet = mix(s.wet, 1.0, s.puddle);
        s.light = 1.0 - rain.look.x * s.puddle;
        let ripple = rain_ripples(p, RAIN_RIPPLE_CELL, RAIN_RIPPLE_RADIUS, RAIN_RIPPLE_WIDTH, 21u) * s.puddle;
        s.sheen_n = normalize(mix(n, vec3f(0.0, 1.0, 0.0), s.puddle) + vec3f(ripple.x, 0.0, ripple.y) * 0.35);
        s.light *= 1.0 + rain.ripples.x * ripple_fade * ripple.z;
    }

    // Smaller and fainter ones in the film of water on wet ground.
    let damp = saturate((s.rain_wet - 0.4) / 0.4) * smoothstep(0.7, 0.95, n.y) * (1.0 - s.puddle) * rain.ripples.y * ripple_fade;
    if (damp > 0.0) {
        let ripple = rain_ripples(p, rain.ripples.z * 2.6, rain.ripples.z, rain.ripples.z * 0.14, 51u) * damp;
        s.sheen_n = normalize(s.sheen_n + vec3f(ripple.x, 0.0, ripple.y) * 0.35);
        s.light *= 1.0 + rain.ripples.x * ripple.z;
    }

    // Droplets on wet surfaces (not on water), fading with distance.
    let fade = saturate(1.0 - (camera_distance - RAIN_DROP_FADE_START) / RAIN_DROP_FADE_LENGTH);
    let amount = saturate((s.rain_wet - 0.3) / 0.4) * (1.0 - s.puddle) * fade;
    if (amount > 0.0 && rain.look.y > 0.0) {
        var inside = vec2f(0.0);
        let drop = rain_droplet(p, n, amount, &inside);
        s.drop = drop.w * fade;
        s.drop_n = drop.xyz;
        s.drop_uv = inside;
        s.light = s.light * rain_drop_light(inside, s.drop);
    }
    return s;
}

// Sharp main light glint of a droplet (Blinn-Phong power 400, scaled by wet.sheen like the surface sheen).
fn rain_drop_sheen(p: vec3f, s: RainSurface, main_shadow: f32, main_cookie: f32) -> vec3f {
    if (s.drop <= 0.0) {
        return vec3f(0.0);
    }
    return wet_sheen_power(p, s.drop_n, s.drop * 4.0, main_shadow, main_cookie, 400.0);
}
