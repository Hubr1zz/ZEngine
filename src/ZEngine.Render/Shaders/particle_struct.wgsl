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
    flags: u32,         // bit 0 = stuck (collide response stick)
}

const PARTICLE_STUCK: u32 = 1u;
