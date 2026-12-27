// D23 particles to draw: after the last step of a frame, one thread per pool slot in use puts the slots that show something
// into the list the draw takes its instances from (particle_draw.wgsl) and counts them in its indirect arguments. The order
// is whatever the GPU makes of it, which the blending of the draw forgives up to rounding.
// particle_struct.wgsl is prepended at load time.

@group(0) @binding(0) var<storage, read> particles: array<Particle>;
@group(0) @binding(1) var<storage, read_write> live: LiveParticlesOut;

// LiveParticles of particle_struct.wgsl with the count atomic.
struct LiveParticlesOut {
    vertex_count: u32,
    instance_count: atomic<u32>,
    first_vertex: u32,
    first_instance: u32,
    used: u32,
    _pad0: u32,
    _pad1: u32,
    _pad2: u32,
    slots: array<u32>,
}

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) gid: vec3u) {
    let slot = gid.x;
    if (slot >= live.used) {
        return;
    }
    if (particles[slot].life <= 0.0) {
        return;
    }
    let color = particles[slot].color;
    if (max(color.r, max(color.g, color.b)) <= 0.0) {
        return;
    }
    live.slots[atomicAdd(&live.instance_count, 1u)] = slot;
}
