// D23 particle record, shared by the generated simulation shaders and the particle draw shader. Mirrors GpuParticle in
// Particles/ParticleGpuTypes.cs (64 bytes). One fixed-size pool per particle type; nothing is allocated per frame.

struct Particle {
    pos: vec3f,
    age: f32,           // seconds since spawn
    vel: vec3f,
    life: f32,          // lifetime in seconds; <= 0 = dead (or not spawned yet)
    color: vec3f,       // lit radiance (linear display units) written by the simulation's shade step; 0 = not drawn
    size: f32,          // meters: streak width / sprite diameter
    emitter: u32,       // index into the emitter table
    generation: u32,    // spawn generation of this slot + 1 (0 = never spawned)
    brightness: f32,    // per-particle multiplier (spawn.brightness x emitter brightness)
    flags: u32,         // bit 0 = stuck (collide response stick, render.ring, render.wave); a hit record: bit 1 = on water
}

// The slots of one type the draw shows, behind the arguments of its indirect draw (particle_live.wgsl writes it).
struct LiveParticles {
    vertex_count: u32,
    instance_count: u32,
    first_vertex: u32,
    first_instance: u32,
    used: u32,          // slots in use (TypeResources.UsedSlots)
    _pad0: u32,
    _pad1: u32,
    _pad2: u32,
    slots: array<u32>,
}

const PARTICLE_STUCK: u32 = 1u;
const PARTICLE_ON_WATER: u32 = 2u;

// A unit vector in the plane with normal n (unit length).
fn surface_tangent(n: vec3f) -> vec3f {
    let reference = select(vec3f(0.0, 1.0, 0.0), vec3f(1.0, 0.0, 0.0), abs(n.y) > 0.9);
    return normalize(cross(reference, n));
}
