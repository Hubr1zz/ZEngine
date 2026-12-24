// Custom update module "eddy" (example of the D23 custom WGSL interface; dust.particle lists it as wgsl:eddy). Each mote
// is pulled toward a slow horizontal circle of its own phase, so the dust drifts instead of hanging still.
// Interface (docs/粒子系统.md, "自定义 WGSL 模块"): define fn <name>(p: ptr<function, Particle>, c: UpdateContext) and change
// (*p).vel (or (*p).pos); the constants UPDATE_EDDY_<PARAM> come from the type text keys update.eddy.<param>.
fn eddy(p: ptr<function, Particle>, c: UpdateContext) {
    let phase = rand01(particle_hash(c.seed, c.id, (*p).generation, 7u)) * 6.2831853;
    let angle = c.time * UPDATE_EDDY_FREQUENCY * 6.2831853 + phase;
    let target_velocity = vec3f(cos(angle), 0.0, sin(angle)) * UPDATE_EDDY_SPEED;
    let horizontal = vec3f((*p).vel.x, 0.0, (*p).vel.z);
    (*p).vel = (*p).vel + (target_velocity - horizontal) * (1.0 - exp(-UPDATE_EDDY_COUPLING * c.dt));
}
