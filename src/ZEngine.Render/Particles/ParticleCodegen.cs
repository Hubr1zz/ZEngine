using System.Globalization;
using System.Numerics;
using System.Text;

namespace ZEngine.Render;

/// <summary>
/// Generates the dedicated WGSL of a particle type (D23): every module parameter becomes a constant and every module a
/// few inlined lines in the stage functions spawn_modules / update_modules / collide_modules / shade_modules, so the
/// compiler folds them (no uber-shader branching). The output depends only on the type text (and its custom WGSL
/// files): same text, same bytes (invariant number formatting, LF, fixed order). The framework around it is
/// particle_common.wgsl + particle_sim.wgsl (simulation) and particle_draw.wgsl (draw).
/// </summary>
public static class ParticleCodegen
{
    /// <summary>The generated part of the simulation shader (constants, stage functions, custom modules).</summary>
    public static string SimulationModules(ParticleType type)
    {
        var text = new StringBuilder();
        Header(text, type);
        text.Append("// ---- module constants ----\n");
        foreach (var stage in Enum.GetValues<ParticleStage>())
        {
            foreach (var module in type.Modules(stage))
                Constants(text, stage, module);
        }
        text.Append('\n');
        Stage(text, "fn spawn_modules(p: ptr<function, Particle>, s: SpawnContext) {", type, ParticleStage.Spawn);
        Stage(text, "fn update_modules(p: ptr<function, Particle>, c: UpdateContext) {", type, ParticleStage.Update);
        Stage(text, "fn collide_modules(p: ptr<function, Particle>, c: UpdateContext) {", type, ParticleStage.Collide);
        Shade(text, type);
        foreach (var module in type.Modules(ParticleStage.Update).Where(m => m.IsCustom))
        {
            text.Append($"\n// ---- custom module {ParticleType.CustomPrefix}{module.Name} ({module.Name}.wgsl, copied verbatim) ----\n");
            text.Append(module.CustomSource!.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n')).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>The generated part of the draw shader: the render shape constants.</summary>
    public static string DrawConstants(ParticleType type)
    {
        var text = new StringBuilder();
        Header(text, type);
        var streak = type.Find(ParticleStage.Render, "streak");
        var ring = type.Find(ParticleStage.Render, ParticleType.Ring);
        var wave = type.Find(ParticleStage.Render, ParticleType.Wave);
        var shape = streak ?? ring ?? wave ?? type.Find(ParticleStage.Render, "sprite")!;
        text.Append($"const SHAPE_STREAK: bool = {(streak != null ? "true" : "false")};\n");
        text.Append($"const SHAPE_RING: bool = {(ring != null ? "true" : "false")};\n");
        text.Append($"const SHAPE_RING_WIDTH: f32 = {Float(ring?.Param("width").Float ?? 0f)};\n");
        text.Append($"const SHAPE_WAVE: bool = {(wave != null ? "true" : "false")};\n");
        text.Append($"const SHAPE_WAVE_RINGS: f32 = {Float(wave?.Param("rings").Float ?? 0f)};\n");
        text.Append($"const SHAPE_STRETCH: f32 = {Float(streak?.Param("stretch").Float ?? 0f)};\n");
        text.Append($"const SHAPE_MIN_PX: f32 = {Float(wave != null ? 0f : shape.Param("min_px").Float)};\n");
        text.Append($"const SHAPE_SOFT_DEPTH: f32 = {Float(shape.Param("soft_depth").Float)};\n");
        text.Append($"const SHAPE_REACTIVE: f32 = {Float(shape.Param("reactive").Float)};\n");
        return text.ToString();
    }

    /// <summary>
    /// The complete simulation shader as compiled: framework files plus <see cref="SimulationModules"/>, LF line endings
    /// whatever the checkout's (so the written file is byte-stable). <paramref name="hitRecords"/> = first index of the
    /// hit records in the pool of a type with a hit list, 0 = none.
    /// </summary>
    public static string SimulationSource(ParticleType type, int hitRecords = 0) => Framework() + SimulationModules(type) + $"\nconst HIT_RECORDS: u32 = {hitRecords}u;\n\n" + Library("particle_sim.wgsl");

    /// <summary>
    /// The simulation shader of a type that spawns where the particles of another one hit: <paramref name="count"/> per
    /// hit, in <paramref name="slots"/> slots from <paramref name="first"/> on in the pool of that type, whose own <paramref name="hitRecords"/> slots come first, then their hit records.
    /// </summary>
    public static string HitSimulationSource(ParticleType type, int hitRecords, int first, int slots, int count, HitSurface on = HitSurface.Any) => Framework() + SimulationModules(type) + $"\nconst HIT_RECORDS: u32 = {hitRecords}u;\nconst HIT_FIRST: u32 = {first}u;\nconst HIT_SLOTS: u32 = {slots}u;\nconst HIT_PARENTS: u32 = {hitRecords}u;\nconst HIT_COUNT: u32 = {count}u;\nconst HIT_ON: u32 = {(uint)on}u;\n\n" + Library("particle_sim_hit.wgsl");

    /// <summary>The shader that lists the particles to draw, the same for every type, LF line endings.</summary>
    public static string LiveSource() => Library("particle_struct.wgsl") + Library("particle_live.wgsl");

    private static string Framework() => Library("common.wgsl") + Library("scene_common.wgsl") + Library("shade_light.wgsl") + Library("shade_fog.wgsl") + Library("particle_struct.wgsl") + Library("rain_map.wgsl") + Library("particle_common.wgsl");

    /// <summary>The complete draw shader as compiled, LF line endings.</summary>
    public static string DrawSource(ParticleType type) => Library("common.wgsl") + Library("particle_struct.wgsl") + DrawConstants(type) + Library("particle_draw.wgsl");

    private static string Library(string name) => ShaderLibrary.Load(name).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static void Header(StringBuilder text, ParticleType type)
    {
        text.Append($"// Generated by ParticleCodegen from {type.Source} (particle type '{type.Name}'). Derived data: rewritten on load,\n");
        text.Append("// not tracked, do not edit; change the type text instead (docs/粒子系统.md).\n");
        foreach (var stage in Enum.GetValues<ParticleStage>())
        {
            var names = type.Modules(stage).Select(m => m.IsCustom ? ParticleType.CustomPrefix + m.Name : m.Name);
            text.Append($"// {ParticleType.StageKey(stage)}: {string.Join(' ', names)}\n");
        }
        text.Append('\n');
    }

    private static void Constants(StringBuilder text, ParticleStage stage, ParticleModule module)
    {
        foreach (var param in module.Params)
        {
            var name = param.ConstantName(stage, module.Name);
            switch (param.Kind)
            {
                case ParticleParamKind.Float:
                    text.Append($"const {name}: f32 = {Float(param.Float)};\n");
                    break;
                case ParticleParamKind.Vec3:
                    text.Append($"const {name}: vec3f = {Vec3(param.Vec3)};\n");
                    break;
                case ParticleParamKind.Response:
                    text.Append($"const {name}: u32 = {(int)param.Response}u; // {param.Response.ToString().ToLowerInvariant()}\n");
                    text.Append($"const {name[..^"RESPONSE".Length]}RESTITUTION: f32 = {Float(param.Restitution)};\n");
                    break;
                default:
                    text.Append($"// {name} = {param.Text}: resolved against the palette at load (emitter table row)\n");
                    break;
            }
        }
    }

    private static void Stage(StringBuilder text, string signature, ParticleType type, ParticleStage stage)
    {
        text.Append(signature).Append('\n');
        foreach (var module in type.Modules(stage))
        {
            text.Append($"    // {(module.IsCustom ? ParticleType.CustomPrefix : "")}{module.Name}\n");
            foreach (var line in Body(stage, module))
                text.Append("    ").Append(line).Append('\n');
        }
        if (stage == ParticleStage.Spawn && type.IsFlat)
            text.Append("    // render.ring, render.wave: lies on the surface\n    (*p).vel = s.normal;\n    (*p).flags = PARTICLE_STUCK;\n");
        text.Append("}\n\n");
    }

    private static void Shade(StringBuilder text, ParticleType type)
    {
        text.Append("fn shade_modules(p: Particle, e: Emitter) -> vec3f {\n");
        text.Append("    var color = vec3f(0.0);\n");
        foreach (var module in type.Modules(ParticleStage.Render))
        {
            var lines = Body(ParticleStage.Render, module);
            if (lines.Length == 0)
                continue;
            text.Append($"    // {module.Name}\n");
            foreach (var line in lines)
                text.Append("    ").Append(line).Append('\n');
        }
        text.Append("    return color;\n");
        text.Append("}\n");
    }

    /// <summary>Inlined WGSL of one module. Spawn random salts are fixed per module (1..9), so adding a module does not reshuffle the others.</summary>
    private static string[] Body(ParticleStage stage, ParticleModule module)
    {
        if (module.IsCustom)
            return [$"{module.Name}(p, c);"];
        string C(string param) => module.Param(param).ConstantName(stage, module.Name);
        return (stage, module.Name) switch
        {
            (ParticleStage.Spawn, "lifetime") => [$"(*p).life = mix({C("min")}, {C("max")}, spawn_rand(s, 1u));"],
            (ParticleStage.Spawn, "size") => [$"(*p).size = mix({C("min")}, {C("max")}, spawn_rand(s, 2u));"],
            (ParticleStage.Spawn, "velocity") => [$"(*p).vel = {C("base")} + (vec3f(spawn_rand(s, 3u), spawn_rand(s, 4u), spawn_rand(s, 5u)) * 2.0 - 1.0) * {C("jitter")};"],
            (ParticleStage.Spawn, "brightness") => [$"(*p).brightness = mix({C("min")}, {C("max")}, spawn_rand(s, 6u));"],
            (ParticleStage.Spawn, "cone") => [$"(*p).vel = cone_velocity(s, {C("min")}, {C("max")}, {C("inner")}, {C("outer")});"],
            (ParticleStage.Update, "gravity") => [$"(*p).vel = (*p).vel + {C("accel")} * c.dt;"],
            (ParticleStage.Update, "drag") => [$"(*p).vel = (*p).vel * exp(-{C("rate")} * c.dt);"],
            (ParticleStage.Update, "wind") => [$"(*p).vel = (*p).vel + (wind_velocity((*p).pos, c.time) - (*p).vel) * (1.0 - exp(-{C("coupling")} * c.dt));"],
            (ParticleStage.Update, "turbulence") => [$"(*p).vel = (*p).vel + turbulence_accel((*p).pos, c.time, {C("scale")}, {C("speed")}) * ({C("strength")} * c.dt);"],
            (ParticleStage.Collide, "depth") => [$"collide_depth(p, {C("thickness")}, {C("response")}, {Restitution(stage, module)});"],
            (ParticleStage.Collide, "colliders") => [$"collide_scene(p, {C("response")}, {Restitution(stage, module)});"],
            (ParticleStage.Render, "light") => [$"color = particle_shade(p, e.row, {C("brightness")}, {C("phase_g")}, {C("ambient")});"],
            (ParticleStage.Render, ParticleType.Wave) => [$"color = vec3f({C("strength")} * p.brightness * particle_fog(p.pos));"],
            (ParticleStage.Render, "fade") => [$"color = color * particle_fade(p.age / p.life, {C("in")}, {C("out")});"],
            (ParticleStage.Render, _) => [],
            _ => throw new InvalidOperationException($"no code for module {stage}.{module.Name}"),
        };
    }

    private static string Restitution(ParticleStage stage, ParticleModule module)
    {
        var name = module.Param("response").ConstantName(stage, module.Name);
        return name[..^"RESPONSE".Length] + "RESTITUTION";
    }

    /// <summary>WGSL f32 literal: shortest round-trip digits, invariant culture, always with '.' or an exponent.</summary>
    public static string Float(float value)
    {
        var text = value.ToString("R", CultureInfo.InvariantCulture).Replace('E', 'e');
        if (text.Contains('.') || text.Contains('e'))
            return text;
        return text + ".0";
    }

    private static string Vec3(Vector3 v) => $"vec3f({Float(v.X)}, {Float(v.Y)}, {Float(v.Z)})";
}
