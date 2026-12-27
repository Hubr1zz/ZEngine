// D23 particle simulation step (one thread per pool slot), appended after the generated modules. Slot `local` of an
// emitter spawns generation n at cycle n x capacity + local (cycle = rate x seconds): a fixed schedule from the frame
// clock, so the pool needs no free list, no atomics and no CPU bookkeeping, and the result does not depend on thread
// order. A slot whose particle died early (collision) waits for its next generation. capacity = ceil(rate x max
// lifetime), so a particle always ends before its slot respawns. The cycles come wrapped from the CPU (Emitter.cycles /
// wraps from ParticleClock.cs, which mirrors this schedule), so the f32 math stays exact however long the run.
// A runtime throttle below 1 skips a generation when its hash is above the throttle (the slot stays empty until its
// next generation); at 1 nothing changes.
// A type with a `hit` list keeps one record per slot behind its slots (HIT_RECORDS = their first index, 0 = no list): the
// last hit of the slot as a Particle with pos, vel = surface normal, brightness, generation = simulation frame + 1 and
// flags = PARTICLE_ON_WATER.
// particle_sim_hit.wgsl spawns from them.

@compute @workgroup_size(64)
fn cs_main(@builtin(global_invocation_id) gid: vec3u) {
    let slot = gid.x;
    if (slot >= select(arrayLength(&particles), HIT_RECORDS, HIT_RECORDS > 0u)) {
        return;
    }
    var p = particles[slot];
    let e = emitters[p.emitter];
    if (e.enabled == EMITTER_LEFT_OUT) {
        return;
    }
    let local = slot - e.first;
    var spawned_now = false;
    var cycles = e.cycles - f32(local);
    var wraps = e.wraps;
    if (cycles < 0.0 && wraps > 0u) {
        cycles = cycles + e.period;
        wraps = wraps - 1u;
    }
    if (e.enabled != 0u && cycles >= 0.0) {
        let in_wrap = min(u32(floor(cycles / f32(e.capacity))), e.generations - 1u);
        let gen = wraps * e.generations + in_wrap;
        if (gen + 1u != p.generation && rand01(particle_hash(e.seed, local, gen, 9001u)) >= e.throttle) {
            p.generation = gen + 1u;
            p.life = 0.0;
        }
        if (gen + 1u != p.generation) {
            let index = p.emitter;
            p = spawn_particle(e, index, SpawnContext(local, e.seed, gen, vec3f(0.0, 1.0, 0.0)));
            p.age = max((cycles - f32(in_wrap) * f32(e.capacity)) / e.rate, 0.0);
            p.pos = p.pos + p.vel * p.age;
            spawned_now = true;
        }
    }
    step_particle(&p, e, local, spawned_now);
    particles[slot] = p;
    if (HIT_RECORDS > 0u && any(hit_normal != vec3f(0.0))) {
        var record: Particle;
        record.pos = hit_pos;
        record.vel = hit_normal;
        record.brightness = p.brightness;
        record.generation = sim.frame + 1u;
        record.flags = select(0u, PARTICLE_ON_WATER, on_water(hit_pos));
        particles[HIT_RECORDS + slot] = record;
    }
}
