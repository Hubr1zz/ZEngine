// D23 particle simulation framework, prepended (after common.wgsl, scene_common.wgsl, shade_light.wgsl and particle_struct.wgsl) to every
// generated particle compute shader (ParticleCodegen). The generated part defines spawn_modules, update_modules,
// collide_modules and shade_modules plus the module constants; particle_sim.wgsl holds cs_main. Group 0 is the scene
// bind group (SceneBindings: lights, shadows, cookies, palette, fog, probes); group 1 is the particle data below.
// Presentation only (D10): nothing here is read back; the random numbers depend only on seed, particle id and frame.

// Emitter table entry (GpuParticleEmitter, 80 bytes): one per emitter of the scene. The table
// is uploaded per simulation step (dynamic offset) for the spawn clock fields at the end.
struct Emitter {
    shape_a: vec3f,     // point / box center / disc center / line start
    shape: u32,         // 0 point, 1 box, 2 disc (horizontal, y up), 3 line
    shape_b: vec3f,     // box half extents / disc (radius, 0, 0) / line end
    first: u32,         // first slot of this emitter in the type's pool
    rate: f32,          // particles per second
    capacity: u32,      // slots = ceil(rate x max lifetime)
    seed: u32,          // hash of the run seed and the emitter name
    row: u32,           // palette row of every light component, ATMOSPHERE_ROW = the fog rows (sun / lamp / fog)
    brightness: f32,
    enabled: u32,       // 0 = spawns nothing (live particles finish their life), EMITTER_LEFT_OUT = not simulated in this step
    period: f32,        // spawn cycles per clock wrap (ParticleClock.Period: whole generations, about 2^20 cycles)
    generations: u32,   // generations per clock wrap
    cycles: f32,        // this step's spawn clock (ParticleClock, double precision on the CPU): cycles (rate x seconds)
    wraps: u32,         // since the last wrap, and the wraps before; keeps every f32 of the schedule small
    throttle: f32,      // share of the scheduled spawns that happen (runtime, e.g. eave drips x wetness; 1 = all)
    floor: f32,         // height at which its particles end; FLOOR_RAIN_MAP = the top surface of the rain map
    hit_scale: vec4f,   // of a type in a hit list: factor on its count on the ground (x) and on water (y), on its size there (z, w)
}

// One simulation step (GpuParticleStep, 48 bytes, a 256-byte slot of a dynamic-offset uniform buffer; prewarm uses several).
struct ParticleStep {
    frame: u32,         // simulation frame since the last reset
    time: f32,          // frame x dt
    dt: f32,
    shade: u32,         // 1 = compute the lit color (last step of a frame)
    wind_count: u32,
    collider_count: u32,
    _pad0: u32,
    _pad1: u32,
    water: vec4f,       // the water patch: center x, z, half its side (0 = no water), level at rest
}

// Scene wind volume (particle.wind.<name>, GpuWindVolume).
struct WindVolume {
    center: vec3f,
    shape: u32,         // 0 box, 1 sphere
    extent: vec3f,      // box half extents / sphere (radius, 0, 0)
    falloff: f32,       // meters outside the shape over which the wind fades out
    velocity: vec3f,    // air velocity, m/s
    turbulence: f32,    // m/s of value-noise gusts added to the velocity
}

// Scene particle collider (particle.collider.<name>, GpuParticleCollider); only particles collide with it.
struct Collider {
    a: vec3f,           // plane point / box center / sphere center
    kind: u32,          // 0 plane, 1 box, 2 sphere
    b: vec3f,           // plane normal / box half extents / sphere (radius, 0, 0)
    _pad0: u32,
}

@group(1) @binding(0) var<storage, read_write> particles: array<Particle>;
@group(1) @binding(1) var<storage, read> emitters: array<Emitter>;
@group(1) @binding(2) var<uniform> sim: ParticleStep;
@group(1) @binding(3) var<storage, read> winds: array<WindVolume>;
@group(1) @binding(4) var<storage, read> colliders: array<Collider>;
@group(1) @binding(5) var scene_depth: texture_depth_2d;
@group(1) @binding(6) var froxel_integrated: texture_3d<f32>;
@group(1) @binding(7) var froxel_sampler: sampler;
@group(1) @binding(8) var<uniform> rain: Rain;
@group(1) @binding(9) var rain_map: texture_2d_array<f32>;

const ATMOSPHERE_ROW: u32 = 0xFFFFFFFEu;
const EMITTER_LEFT_OUT: u32 = 2u;
const FLOOR_RAIN_MAP: f32 = 1e30;
const RESPONSE_DIE: u32 = 0u;
const RESPONSE_STICK: u32 = 1u;
const RESPONSE_BOUNCE: u32 = 2u;
// Lift off a surface after a stick / bounce response, meters.
const SURFACE_LIFT: f32 = 0.002;

// ---- random numbers: hash of (seed, particle id, generation or frame, salt), no state ----

fn pcg(v: u32) -> u32 {
    let state = v * 747796405u + 2891336453u;
    let word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

fn particle_hash(seed: u32, id: u32, n: u32, salt: u32) -> u32 {
    return pcg(pcg(pcg(seed + salt * 0x9E3779B9u) ^ id) + n);
}

// Uniform in [0, 1) from the top 24 bits.
fn rand01(h: u32) -> f32 {
    return f32(h >> 8u) * (1.0 / 16777216.0);
}

// Inputs of the spawn stage: emitter-local slot id, emitter seed, spawn generation of the slot, and the normal of the
// surface it comes from (a type of a `hit` list; up for the particles of an emitter).
struct SpawnContext {
    id: u32,
    seed: u32,
    generation: u32,
    normal: vec3f,
}

// Random number of the spawn stage: fixed for one particle life (depends on the generation, not the frame).
fn spawn_rand(s: SpawnContext, salt: u32) -> f32 {
    return rand01(particle_hash(s.seed, s.id, s.generation, salt));
}

// Module cone: a speed in [speed_min, speed_max] at an angle in [inner, outer] degrees to the surface normal (salts 7..9).
fn cone_velocity(s: SpawnContext, speed_min: f32, speed_max: f32, inner: f32, outer: f32) -> vec3f {
    let angle = radians(mix(inner, outer, spawn_rand(s, 7u)));
    let turn = spawn_rand(s, 8u) * 2.0 * PI;
    let tangent = surface_tangent(s.normal);
    let side = tangent * cos(turn) + cross(s.normal, tangent) * sin(turn);
    return (s.normal * cos(angle) + side * sin(angle)) * mix(speed_min, speed_max, spawn_rand(s, 9u));
}

// Inputs of the update and collide stages (custom WGSL modules receive this).
struct UpdateContext {
    dt: f32,
    time: f32,
    frame: u32,
    id: u32,            // emitter-local slot id
    seed: u32,          // emitter seed
    age01: f32,         // age / lifetime at the start of the step
}

// Random number of the update stage: new every frame. Custom modules pass their own salt (any u32).
fn update_rand(c: UpdateContext, salt: u32) -> f32 {
    return rand01(particle_hash(c.seed, c.id, c.frame, salt + 0x51ED27u));
}

// ---- value noise (turbulence, gusts) ----

fn lattice(c: vec3i) -> f32 {
    return rand01(pcg(u32(c.x) * 73856093u ^ u32(c.y) * 19349663u ^ u32(c.z) * 83492791u));
}

fn value_noise(p: vec3f) -> f32 {
    let i = vec3i(floor(p));
    let f = p - floor(p);
    let u = f * f * (3.0 - 2.0 * f);
    let x00 = mix(lattice(i), lattice(i + vec3i(1, 0, 0)), u.x);
    let x10 = mix(lattice(i + vec3i(0, 1, 0)), lattice(i + vec3i(1, 1, 0)), u.x);
    let x01 = mix(lattice(i + vec3i(0, 0, 1)), lattice(i + vec3i(1, 0, 1)), u.x);
    let x11 = mix(lattice(i + vec3i(0, 1, 1)), lattice(i + vec3i(1, 1, 1)), u.x);
    return mix(mix(x00, x10, u.y), mix(x01, x11, u.y), u.z);
}

// Vector value noise in [-1, 1]^3.
fn noise_vec3(p: vec3f) -> vec3f {
    let n = vec3f(value_noise(p), value_noise(p + vec3f(31.4, 7.1, 13.7)), value_noise(p + vec3f(-17.3, 23.9, 5.3)));
    return n * 2.0 - 1.0;
}

// Module turbulence: noise of cell size scale (m) drifting at speed (1/s); scaled by the caller's strength.
fn turbulence_accel(p: vec3f, time: f32, scale: f32, speed: f32) -> vec3f {
    return noise_vec3(p / max(scale, 1e-3) + vec3f(time * speed));
}

// ---- scene wind volumes ----

fn wind_weight(w: WindVolume, p: vec3f) -> f32 {
    var outside = 0.0;
    if (w.shape == 0u) {
        outside = length(max(abs(p - w.center) - w.extent, vec3f(0.0)));
    } else {
        outside = max(length(p - w.center) - w.extent.x, 0.0);
    }
    if (w.falloff <= 0.0) {
        return select(0.0, 1.0, outside <= 0.0);
    }
    return 1.0 - smoothstep(0.0, w.falloff, outside);
}

// Air velocity at p: the weighted sum of the wind volumes, each with value-noise gusts of its turbulence.
fn wind_velocity(p: vec3f, time: f32) -> vec3f {
    var v = vec3f(0.0);
    for (var i = 0u; i < sim.wind_count; i = i + 1u) {
        let w = winds[i];
        let weight = wind_weight(w, p);
        if (weight <= 0.0) {
            continue;
        }
        v = v + weight * (w.velocity + w.turbulence * noise_vec3(p * 0.35 + vec3f(time * 0.25)));
    }
    return v;
}

// ---- hits (docs/粒子系统.md 2.4): where a particle struck a surface, for the types of its `hit` list ----

// Slowest speed into the surface that counts (m/s): a drop passing behind a wall, which the depth buffer cannot tell from
// one inside it, moves along the wall, and a particle at rest does not strike anything.
const HIT_MIN_SPEED: f32 = 0.5;

var<private> hit_pos: vec3f;
var<private> hit_normal: vec3f;     // 0 = no hit in this step

// Notes the hit of this step where the path crossed the plane of the surface. A crossing longer ago than the last steps
// means the particle was behind the surface already and only came into view there.
fn particle_hit(p: Particle, surface: vec3f, n: vec3f) {
    let speed = -dot(p.vel, n);
    if (speed < HIT_MIN_SPEED) {
        return;
    }
    let ago = dot(surface - p.pos, n) / speed;
    if (ago < -0.5 * sim.dt || ago > 2.0 * sim.dt) {
        return;
    }
    hit_pos = p.pos - p.vel * ago;
    hit_normal = n;
}

// Highest the waves stand above the level at rest and still count as the water; ground that high next to it does too.
const WATER_REACH: f32 = 0.08;

// Whether a point of a surface is on the water. The visible bed is always covered by the water in the depth buffer.
fn on_water(surface: vec3f) -> bool {
    return all(abs(surface.xz - sim.water.xy) < vec2f(sim.water.z)) && abs(surface.y - sim.water.w) < WATER_REACH;
}

// ---- collisions ----

fn particle_respond(p: ptr<function, Particle>, surface: vec3f, n: vec3f, response: u32, restitution: f32) {
    particle_hit(*p, surface, n);
    if (response == RESPONSE_DIE) {
        (*p).life = 0.0;
        return;
    }
    (*p).pos = surface + n * SURFACE_LIFT;
    if (response == RESPONSE_STICK) {
        (*p).vel = vec3f(0.0);
        (*p).flags = (*p).flags | PARTICLE_STUCK;
        return;
    }
    let vn = dot((*p).vel, n);
    if (vn < 0.0) {
        (*p).vel = (*p).vel - (1.0 + restitution) * vn * n;
    }
}

// Depth-buffer collision: the particle went behind the visible surface at its pixel, by at most thickness meters
// (thicker = it is behind an occluder, not inside it). Only on screen; the jittered matrices match the depth buffer.
// Normal from the neighbouring depth texels, facing the camera.
fn collide_depth(p: ptr<function, Particle>, thickness: f32, response: u32, restitution: f32) {
    let clip = frame.view_proj * vec4f((*p).pos, 1.0);
    if (clip.w <= 0.0) {
        return;
    }
    let ndc = clip.xyz / clip.w;
    if (any(abs(ndc.xy) >= vec2f(1.0)) || ndc.z < 0.0 || ndc.z > 1.0) {
        return;
    }
    let size = vec2i(textureDimensions(scene_depth));
    let coord = clamp(vec2i(vec2f(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5) * frame.viewport), vec2i(1), size - 2);
    let z = textureLoad(scene_depth, coord, 0);
    if (z >= 1.0) {
        return;
    }
    let surface = world_position(vec2f(coord) + 0.5, z);
    let surface_dist = length(surface - frame.camera_pos);
    let particle_dist = length((*p).pos - frame.camera_pos);
    if (particle_dist < surface_dist || particle_dist > surface_dist + thickness) {
        return;
    }
    let sx = world_position(vec2f(coord + vec2i(1, 0)) + 0.5, textureLoad(scene_depth, coord + vec2i(1, 0), 0));
    let sy = world_position(vec2f(coord + vec2i(0, 1)) + 0.5, textureLoad(scene_depth, coord + vec2i(0, 1), 0));
    var n = cross(sx - surface, sy - surface);
    if (dot(n, n) < 1e-12) {
        n = frame.camera_pos - surface;
    }
    n = normalize(n);
    if (dot(n, frame.camera_pos - surface) < 0.0) {
        n = -n;
    }
    particle_respond(p, surface, n, response, restitution);
}

// Analytic colliders: the particle inside a box / sphere or below a plane is moved to the nearest surface point.
fn collide_scene(p: ptr<function, Particle>, response: u32, restitution: f32) {
    for (var i = 0u; i < sim.collider_count; i = i + 1u) {
        if ((*p).life <= 0.0) {
            return;
        }
        let k = colliders[i];
        let q = (*p).pos;
        if (k.kind == 0u) {
            let d = dot(q - k.a, k.b);
            if (d < 0.0) {
                particle_respond(p, q - k.b * d, k.b, response, restitution);
            }
        } else if (k.kind == 1u) {
            let local = q - k.a;
            let depth = k.b - abs(local);
            if (all(depth > vec3f(0.0))) {
                var n = vec3f(sign(local.x), 0.0, 0.0);
                var surface = vec3f(k.a.x + sign(local.x) * k.b.x, q.y, q.z);
                if (depth.y <= depth.x && depth.y <= depth.z) {
                    n = vec3f(0.0, sign(local.y), 0.0);
                    surface = vec3f(q.x, k.a.y + sign(local.y) * k.b.y, q.z);
                } else if (depth.z <= depth.x) {
                    n = vec3f(0.0, 0.0, sign(local.z));
                    surface = vec3f(q.x, q.y, k.a.z + sign(local.z) * k.b.z);
                }
                particle_respond(p, surface, n, response, restitution);
            }
        } else {
            let v = q - k.a;
            let d = length(v);
            if (d < k.b.x) {
                var n = vec3f(0.0, 1.0, 0.0);
                if (d > 1e-6) {
                    n = v / d;
                }
                particle_respond(p, k.a + n * k.b.x, n, response, restitution);
            }
        }
    }
}

// ---- shared light sampling (D23: the same shadows, cookies, palette and fog as surfaces and froxels) ----

// Phase normalized so an isotropic medium gives 1 (4π x Henyey-Greenstein).
fn particle_phase(cos_theta: f32, g: f32) -> f32 {
    return 4.0 * PI * hg_phase(cos_theta, g);
}

// Incident luminance at a particle split like the froxels: main light (sun), local lights (lamp), ambient, each light
// as shade_light.wgsl gives it to a point in the air. Every light is walked, not the particle's cluster cell: the
// simulation is at the 8 storage buffers a stage may bind, the two of the grid do not fit (docs/架构地图.md 第 4 节).
struct ParticleLight {
    sun: f32,
    lamp: f32,
    ambient: f32,
}

fn particle_light(p: vec3f, view_dir: vec3f, g: f32) -> ParticleLight {
    var result = ParticleLight(0.0, 0.0, 0.0);
    for (var i = 0u; i < frame.light_count; i = i + 1u) {
        let light = lights[i];
        let luminous = luminance(light.color) * light.intensity * frame.exposure;
        if (light.kind == 0u) {
            if (i != shadow.main_light) {
                continue;
            }
            var vis = 1.0;
            if (light.shadowed != 0u) {
                // The cascade of its depth along the main camera; a particle beside that frustum has no sun shadow.
                vis = cascade_visibility(cascade_index(dot(p - frame.camera_pos, shadow.camera_forward)), p);
            }
            if (vis > 0.0 && light.cookie_layer != 0u) {
                vis = vis * louver_cookie(light, p, 0.0, fog.vol_sun_tan);
            }
            result.sun = result.sun + luminous * vis * particle_phase(dot(light.direction, -view_dir), g);
            continue;
        }
        // Lit like the surfaces around them (light.range, softened by the lamp's size), not like the fog (vol_range).
        let lamp = volume_light(i, light, p, light.range, light.size);
        if (lamp.atten <= 0.0) {
            continue;
        }
        result.lamp = result.lamp + luminous * lamp.atten * lamp.visibility * particle_phase(dot(-lamp.l, -view_dir), g);
    }
    result.ambient = luminance(frame.ambient);
    let probe = sample_probes(p, vec3f(0.0), false);
    if (probe.valid) {
        result.ambient = result.ambient + probe.mean_radiance;
    }
    return result;
}

// Color of one light component: the palette row's hue at position 1 - exp(-L x fog.palette_scale) times L (the fog's
// unstepped component color, fog_apply.wgsl), so particles take the hue of the light they are in.
fn particle_component(value: f32, row: u32) -> vec3f {
    if (value <= 0.0) {
        return vec3f(0.0);
    }
    return palette_hue(row, 1.0 - exp(-value * fog.palette_scale)) * value;
}

// Froxel transmittance between the camera and p (capped like fog apply, shade_fog.wgsl); additive, so only the
// transmittance: the in-scatter is already in the background (D35).
fn particle_fog(p: vec3f) -> f32 {
    if (fog.enabled == 0u) {
        return 1.0;
    }
    let clip = frame.view_proj_nojitter * vec4f(p, 1.0);
    if (clip.w <= 0.0) {
        return 1.0;
    }
    let pixel = vec2f(clip.x / clip.w * 0.5 + 0.5, 0.5 - clip.y / clip.w * 0.5) * frame.viewport;
    return fog_transmittance(froxel_integrated, froxel_sampler, pixel, length(p - frame.camera_pos));
}

// Module light: lit radiance of a particle (before the draw shader's shape and pixel coverage).
fn particle_shade(p: Particle, row: u32, brightness: f32, g: f32, ambient: f32) -> vec3f {
    let view_dir = normalize(p.pos - frame.camera_pos);
    let l = particle_light(p.pos, view_dir, g);
    var rows = vec3u(fog.sun_row, fog.lamp_row, fog.fog_row);
    if (row != ATMOSPHERE_ROW) {
        rows = vec3u(row);
    }
    use_palette_at(p.pos);
    let c = particle_component(l.sun, rows.x) + particle_component(l.lamp, rows.y) + particle_component(l.ambient * ambient, rows.z);
    return c * (brightness * p.brightness * particle_fog(p.pos));
}

// Module fade: ramps in over the first fade_in and out over the last fade_out of the lifetime.
fn particle_fade(age01: f32, fade_in: f32, fade_out: f32) -> f32 {
    var f = 1.0;
    if (fade_in > 0.0) {
        f = f * saturate(age01 / fade_in);
    }
    if (fade_out > 0.0) {
        f = f * saturate((1.0 - age01) / fade_out);
    }
    return f;
}

// ---- spawning ----

// Spawn position on the emitter shape (salts 100..102).
fn emitter_point(e: Emitter, s: SpawnContext) -> vec3f {
    let r = vec3f(spawn_rand(s, 100u), spawn_rand(s, 101u), spawn_rand(s, 102u));
    switch (e.shape) {
        case 1u: {
            return e.shape_a + (r * 2.0 - 1.0) * e.shape_b;
        }
        case 2u: {
            let angle = r.x * 2.0 * PI;
            return e.shape_a + vec3f(cos(angle), 0.0, sin(angle)) * (sqrt(r.y) * e.shape_b.x);
        }
        case 3u: {
            return mix(e.shape_a, e.shape_b, r.x);
        }
        default: {
            return e.shape_a;
        }
    }
}

// Height at which a particle of the emitter ends, so that rain does not get into rooms the camera cannot look into.
fn emitter_floor(e: Emitter, p: vec3f) -> f32 {
    if (e.floor == FLOOR_RAIN_MAP) {
        return rain_height(p);
    }
    return e.floor;
}

// A new particle: defaults, shape position, then the spawn modules.
fn spawn_particle(e: Emitter, emitter_index: u32, s: SpawnContext) -> Particle {
    var p: Particle;
    p.emitter = emitter_index;
    p.generation = s.generation + 1u;
    p.life = 1.0;
    p.size = 0.01;
    p.brightness = 1.0;
    p.pos = emitter_point(e, s);
    spawn_modules(&p, s);
    p.brightness = p.brightness * e.brightness;
    return p;
}

// ---- one step of a live particle ----

// Moves, collides and ages it (not in the step it spawned in), then lights it in the last step of a frame.
fn step_particle(p: ptr<function, Particle>, e: Emitter, local: u32, spawned_now: bool) {
    if ((*p).life > 0.0 && !spawned_now) {
        if (((*p).flags & PARTICLE_STUCK) == 0u) {
            let c = UpdateContext(sim.dt, sim.time, sim.frame, local, e.seed, (*p).age / (*p).life);
            update_modules(p, c);
            (*p).pos = (*p).pos + (*p).vel * sim.dt;
            collide_modules(p, c);
        }
        (*p).age = (*p).age + sim.dt;
    }
    if ((*p).life > 0.0 && (*p).age >= (*p).life) {
        (*p).life = 0.0;
    }
    if ((*p).life > 0.0) {
        let floor_height = emitter_floor(e, (*p).pos);
        if ((*p).pos.y < floor_height) {
            particle_hit(*p, vec3f((*p).pos.x, floor_height, (*p).pos.z), vec3f(0.0, 1.0, 0.0));
            (*p).life = 0.0;
        }
    }
    if (sim.shade != 0u) {
        (*p).color = vec3f(0.0);
        if ((*p).life > 0.0 && shadow.debug_view == 0u) {
            (*p).color = shade_modules(*p, e);
        }
    }
}
