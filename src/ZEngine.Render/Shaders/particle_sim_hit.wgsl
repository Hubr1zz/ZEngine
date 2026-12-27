// Simulation step of a type in the `hit` list of another one (docs/粒子系统.md 2.4), in place of particle_sim.wgsl. Its
// slots lie in the pool of the parent type: every parent slot owns HIT_COUNT of them, which spawn together when the
// record of that slot (particle_sim.wgsl) shows a new hit. So there is no event list, no atomics and no allocation, and
// the result does not depend on thread order. A slot that is still alive at the next hit starts over.
// Emitter.hit_scale changes how many spawn. Above HIT_COUNT they come from a second block of slots with the same order
// (ParticleEmitter.HitBlocks), which the pass leaves out while it is not needed.
// Generated constants: HIT_RECORDS (first record), HIT_FIRST (first slot), HIT_SLOTS, HIT_PARENTS (slots of the parent), HIT_COUNT, HIT_ON (0 = any surface, 1 = ground, 2 = water).
// The parent runs all steps of a frame first; the frame in the record keeps the spawn in its own step.

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) gid: vec3u) {
    let local = gid.x;
    if (local >= HIT_SLOTS) {
        return;
    }
    let slot = HIT_FIRST + local;
    var p = particles[slot];
    let e = emitters[p.emitter];
    let block = local / (HIT_PARENTS * HIT_COUNT);
    let parent = (local / HIT_COUNT) % HIT_PARENTS;
    let record = particles[HIT_RECORDS + parent];
    let is_wet = (record.flags & PARTICLE_ON_WATER) != 0u;
    let listed = HIT_ON == 0u || (HIT_ON == 2u) == is_wet;
    var is_new = listed && record.generation == sim.frame + 1u;
    if (is_new) {
        // A share of one particle comes in that share of the hits.
        let number = f32(block * HIT_COUNT + local % HIT_COUNT);
        let wanted = f32(HIT_COUNT) * select(e.hit_scale.x, e.hit_scale.y, is_wet);
        is_new = number + rand01(particle_hash(e.seed, parent, record.generation, 9002u)) < wanted;
    }
    if (is_new) {
        let index = p.emitter;
        p = spawn_particle(e, index, SpawnContext(local, e.seed, record.generation, record.vel));
        p.generation = record.generation;
        p.pos = record.pos;
        p.brightness = p.brightness * record.brightness;
        p.size = p.size * select(e.hit_scale.z, e.hit_scale.w, is_wet);
    }
    step_particle(&p, e, local, is_new);
    particles[slot] = p;
}
