using System.Globalization;
using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>The four stages of a particle type's module stack, in execution order (D23).</summary>
public enum ParticleStage
{
    Spawn,
    Update,
    Collide,
    Render,
}

/// <summary>Value kind of a module parameter.</summary>
public enum ParticleParamKind
{
    Float,
    Vec3,
    /// <summary>Collision response: <c>die</c>, <c>stick</c> or <c>bounce &lt;restitution&gt;</c>.</summary>
    Response,
    /// <summary>Palette row name, or <c>atmosphere</c> (the fog rows per light component). Resolved at load, not baked.</summary>
    Row,
}

/// <summary>Collision response of a collide module.</summary>
public enum ParticleResponse
{
    Die = 0,
    Stick = 1,
    Bounce = 2,
}

/// <summary>One parameter of a module: <c>&lt;stage&gt;.&lt;module&gt;.&lt;name&gt; = value</c>.</summary>
public sealed record ParticleParam(string Name, ParticleParamKind Kind, float Float, Vector3 Vec3, ParticleResponse Response, float Restitution, string Text)
{
    /// <summary>WGSL constant name: <c>STAGE_MODULE_PARAM</c> in upper case.</summary>
    public string ConstantName(ParticleStage stage, string module) => $"{stage.ToString().ToUpperInvariant()}_{module.ToUpperInvariant()}_{Name.ToUpperInvariant()}";
}

/// <summary>
/// A module in a stage. Built-in modules have a fixed parameter list (<see cref="ParticleModules"/>); a custom WGSL
/// module (<c>wgsl:&lt;name&gt;</c>, update stage only) takes any number of float or vec3 parameters and brings the
/// source of <c>&lt;name&gt;.wgsl</c> next to the type file.
/// </summary>
public sealed record ParticleModule(string Name, IReadOnlyList<ParticleParam> Params, string? CustomSource)
{
    public bool IsCustom => CustomSource != null;

    public ParticleParam Param(string name) => Params.First(p => p.Name == name);
}

/// <summary>
/// A parsed particle type (D23): the module stacks of the four stages, read from a <c>.particle</c> text. The format
/// is described in docs/粒子系统.md; the generator is <see cref="ParticleCodegen"/>.
/// </summary>
public sealed class ParticleType
{
    public const string Extension = ".particle";
    public const string CustomPrefix = "wgsl:";
    /// <summary>Palette row value meaning "the atmosphere rows of the fog, one per light component".</summary>
    public const string AtmosphereRow = "atmosphere";
    /// <summary>The render module of a ripple that lies on a surface.</summary>
    public const string Ring = "ring";
    /// <summary>The render module of the rings a drop sends out on water: lighter and darker, no light of its own.</summary>
    public const string Wave = "wave";
    /// <summary>Key of the types that spawn where a particle hits a surface: <c>hit = splash ripple</c>, <c>hit.splash.count = 3</c>.</summary>
    public const string HitKey = "hit";
    /// <summary>Most particles of one type per hit.</summary>
    public const int MaxHitCount = 16;

    private ParticleType(string name, string source, IReadOnlyDictionary<ParticleStage, IReadOnlyList<ParticleModule>> stages, IReadOnlyList<ParticleHit> hits)
    {
        Name = name;
        Source = source;
        Stages = stages;
        Hits = hits;
    }

    /// <summary>Type name = file name without extension; emitters reference it (particle.emitter.&lt;name&gt;.type).</summary>
    public string Name { get; }

    /// <summary>File name or other label of the text, for messages and the generated header.</summary>
    public string Source { get; }

    public IReadOnlyDictionary<ParticleStage, IReadOnlyList<ParticleModule>> Stages { get; }

    /// <summary>What spawns where a particle of this type hits a surface (docs/粒子系统.md 2.4).</summary>
    public IReadOnlyList<ParticleHit> Hits { get; }

    public IReadOnlyList<ParticleModule> Modules(ParticleStage stage) => Stages[stage];

    public ParticleModule? Find(ParticleStage stage, string name) => Stages[stage].FirstOrDefault(m => m.Name == name);

    /// <summary>Upper bound of a particle's lifetime (spawn.lifetime.max, else 1 s): sizes the emitter pools.</summary>
    public float MaxLifetime => Find(ParticleStage.Spawn, "lifetime")?.Param("max").Float ?? ParticleModules.DefaultLifetime;

    /// <summary>The palette row parameter of render.light (a row name or <see cref="AtmosphereRow"/>, also for a <see cref="Wave"/>, which has no light module).</summary>
    public string LightRow => Find(ParticleStage.Render, "light")?.Param("row").Text ?? AtmosphereRow;

    public bool IsWave => Find(ParticleStage.Render, Wave) != null;

    /// <summary>Lies still on the surface it spawned on.</summary>
    public bool IsFlat => IsWave || Find(ParticleStage.Render, Ring) != null;

    /// <summary>Loads <paramref name="path"/>; custom WGSL modules and the types of the hit list are read from the same folder.</summary>
    public static ParticleType Load(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return Load(path, name => LoadHit(directory, name));
    }

    private static ParticleType Load(string path, Func<string, ParticleType?>? hitType)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return Parse(Path.GetFileNameWithoutExtension(path), File.ReadAllText(path), Path.GetFileName(path), name => ReadCustom(directory, name), hitType);
    }

    private static ParticleType? LoadHit(string directory, string name)
    {
        var path = Path.Combine(directory, name + Extension);
        if (!File.Exists(path))
            return null;
        return Load(path, null);
    }

    private static string? ReadCustom(string directory, string name)
    {
        var path = Path.Combine(directory, name + ".wgsl");
        if (!File.Exists(path))
            return null;
        return File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>
    /// Strict parse. <paramref name="customSource"/> returns the WGSL source of a custom module by name (null = missing),
    /// <paramref name="hitType"/> a type of the hit list (null = missing; without the function the type may not have a list).
    /// Throws <see cref="FormatException"/> naming <paramref name="source"/> and the key.
    /// </summary>
    public static ParticleType Parse(string name, string text, string source, Func<string, string?> customSource, Func<string, ParticleType?>? hitType = null)
    {
        if (!ParamFile.TryParse(text, out var file, out var error))
            throw new FormatException($"{source}: {error}");
        try
        {
            if (!IsValidName(name))
                throw new FormatException($"type name '{name}' must be lower-case letters, digits and '_'");
            var reader = new ParamReader(file);
            var stages = new Dictionary<ParticleStage, IReadOnlyList<ParticleModule>>();
            ValidateRender(reader);
            foreach (var stage in Enum.GetValues<ParticleStage>())
                stages[stage] = ReadStage(reader, stage, customSource);
            var hits = ReadHits(reader, hitType);
            reader.EnsureAllRead();
            Validate(stages);
            if (hits.Count > 0 && stages[ParticleStage.Collide].Count == 0)
                throw new FormatException($"'{HitKey}': the type has no collide module, so it never hits anything");
            return new ParticleType(name, source, stages, hits);
        }
        catch (FormatException e)
        {
            throw new FormatException($"{source}: {e.Message}", e);
        }
    }

    /// <summary>Type, module and parameter names: lower-case ASCII letters, digits and '_', starting with a letter.</summary>
    public static bool IsValidName(string name) => name.Length > 0 && name[0] is >= 'a' and <= 'z' && name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');

    private static IReadOnlyList<ParticleHit> ReadHits(ParamReader reader, Func<string, ParticleType?>? hitType)
    {
        if (!reader.Has(HitKey))
            return [];
        if (hitType == null)
            throw new FormatException($"'{HitKey}': a type that another one lists in its '{HitKey}' cannot have a list itself");
        var hits = new List<ParticleHit>();
        foreach (var name in reader.GetString(HitKey).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!IsValidName(name))
                throw new FormatException($"'{HitKey}': '{name}' is not a valid type name");
            if (hits.Any(h => h.Type.Name == name))
                throw new FormatException($"'{HitKey}': type '{name}' listed twice");
            var type = hitType(name) ?? throw new FormatException($"'{HitKey}': type '{name}' needs {name}{Extension} next to the type file");
            var key = $"{HitKey}.{name}.count";
            var count = reader.GetInt32(key);
            if (count is < 1 or > MaxHitCount)
                throw new FormatException($"'{key}' must be 1 to {MaxHitCount}");
            hits.Add(new ParticleHit(type, count, ReadSurface(reader, $"{HitKey}.{name}.on")));
        }
        return hits;
    }

    private static HitSurface ReadSurface(ParamReader reader, string key)
    {
        if (!reader.Has(key))
            return HitSurface.Any;
        return reader.GetString(key) switch
        {
            "ground" => HitSurface.Ground,
            "water" => HitSurface.Water,
            _ => throw new FormatException($"'{key}' must be 'ground' or 'water' (without the key: both)"),
        };
    }

    private static IReadOnlyList<ParticleModule> ReadStage(ParamReader reader, ParticleStage stage, Func<string, string?> customSource)
    {
        var key = StageKey(stage);
        if (!reader.Has(key))
            return [];
        var modules = new List<ParticleModule>();
        foreach (var token in reader.GetString(key).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var custom = token.StartsWith(CustomPrefix, StringComparison.Ordinal);
            var name = custom ? token[CustomPrefix.Length..] : token;
            if (!IsValidName(name))
                throw new FormatException($"'{key}': module '{token}' is not a valid name");
            if (modules.Any(m => m.Name == name))
                throw new FormatException($"'{key}': module '{name}' listed twice");
            modules.Add(custom ? ReadCustomModule(reader, stage, name, customSource) : ReadBuiltin(reader, stage, name));
        }
        return modules;
    }

    private static ParticleModule ReadBuiltin(ParamReader reader, ParticleStage stage, string name)
    {
        var key = StageKey(stage);
        if (!ParticleModules.TryGet(stage, name, out var definition))
            throw new FormatException($"'{key}': unknown module '{name}' (known: {string.Join(", ", ParticleModules.Names(stage))}; custom WGSL: {CustomPrefix}<name>, update stage only)");
        var parameters = definition.Params.Select(p => ReadParam(reader, $"{key}.{name}.{p.Name}", p.Name, p.Kind)).ToArray();
        return new ParticleModule(name, parameters, null);
    }

    private static ParticleModule ReadCustomModule(ParamReader reader, ParticleStage stage, string name, Func<string, string?> customSource)
    {
        var key = StageKey(stage);
        if (stage != ParticleStage.Update)
            throw new FormatException($"'{key}': custom WGSL module '{CustomPrefix}{name}' is only allowed in the update stage");
        if (ParticleModules.TryGet(stage, name, out _))
            throw new FormatException($"'{key}': custom module '{CustomPrefix}{name}' has the name of a built-in module");
        var wgsl = customSource(name) ?? throw new FormatException($"'{key}': custom module '{CustomPrefix}{name}' needs {name}.wgsl next to the type file");
        if (!wgsl.Contains($"fn {name}(", StringComparison.Ordinal))
            throw new FormatException($"{name}.wgsl must define 'fn {name}(p: ptr<function, Particle>, c: UpdateContext)'");
        var prefix = $"{key}.{name}.";
        var parameters = new List<ParticleParam>();
        foreach (var paramKey in reader.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var paramName = paramKey[prefix.Length..];
            if (!IsValidName(paramName))
                throw new FormatException($"'{paramKey}': parameter name must be lower-case letters, digits and '_'");
            var kind = reader.GetString(paramKey).Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 3 ? ParticleParamKind.Vec3 : ParticleParamKind.Float;
            parameters.Add(ReadParam(reader, paramKey, paramName, kind));
        }
        return new ParticleModule(name, parameters, wgsl);
    }

    private static ParticleParam ReadParam(ParamReader reader, string key, string name, ParticleParamKind kind)
    {
        var raw = reader.GetString(key);
        var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        switch (kind)
        {
            case ParticleParamKind.Float:
                if (parts.Length != 1 || !TryFloat(parts[0], out var value))
                    throw new FormatException($"'{key}' must be a number");
                return new ParticleParam(name, kind, value, default, default, 0f, raw);
            case ParticleParamKind.Vec3:
                if (parts.Length != 3 || !TryFloat(parts[0], out var x) || !TryFloat(parts[1], out var y) || !TryFloat(parts[2], out var z))
                    throw new FormatException($"'{key}' must be three numbers");
                return new ParticleParam(name, kind, 0f, new Vector3(x, y, z), default, 0f, raw);
            case ParticleParamKind.Response:
                return ReadResponse(key, name, parts, raw);
            default:
                if (parts.Length != 1)
                    throw new FormatException($"'{key}' must be one palette row name or '{AtmosphereRow}'");
                return new ParticleParam(name, kind, 0f, default, default, 0f, parts[0]);
        }
    }

    private static ParticleParam ReadResponse(string key, string name, string[] parts, string raw)
    {
        if (parts.Length == 1 && parts[0] == "die")
            return new ParticleParam(name, ParticleParamKind.Response, 0f, default, ParticleResponse.Die, 0f, raw);
        if (parts.Length == 1 && parts[0] == "stick")
            return new ParticleParam(name, ParticleParamKind.Response, 0f, default, ParticleResponse.Stick, 0f, raw);
        if (parts.Length == 2 && parts[0] == "bounce" && TryFloat(parts[1], out var restitution) && restitution is >= 0f and <= 1f)
            return new ParticleParam(name, ParticleParamKind.Response, 0f, default, ParticleResponse.Bounce, restitution, raw);
        throw new FormatException($"'{key}' must be 'die', 'stick' or 'bounce <restitution 0..1>'");
    }

    private static bool TryFloat(string text, out float value) => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    /// <summary>Checks the render module list before any parameter is read, so a wrong list is reported as such.</summary>
    private static void ValidateRender(ParamReader reader)
    {
        var key = StageKey(ParticleStage.Render);
        string[] render = reader.Has(key) ? reader.GetString(key).Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];
        if (render.Count(m => m is "streak" or "sprite" or Ring or Wave) != 1)
            throw new FormatException("'render' must list exactly one shape module (streak, sprite, ring or wave)");
        if (render.Contains(Wave) && render.Contains("light"))
            throw new FormatException("'render.wave' only shades the water under it: no light module");
        if (!render.Contains(Wave) && !render.Contains("light"))
            throw new FormatException("'render' must list the light module");
    }

    private static void Validate(Dictionary<ParticleStage, IReadOnlyList<ParticleModule>> stages)
    {
        var lifetime = stages[ParticleStage.Spawn].FirstOrDefault(m => m.Name == "lifetime");
        if (lifetime != null && (lifetime.Param("min").Float <= 0f || lifetime.Param("max").Float < lifetime.Param("min").Float || lifetime.Param("max").Float > ParticleModules.MaxLifetime))
            throw new FormatException($"'spawn.lifetime': need 0 < min <= max <= {ParticleModules.MaxLifetime.ToString(CultureInfo.InvariantCulture)} s");
        if (stages[ParticleStage.Spawn].Any(m => m.Name == "velocity") && stages[ParticleStage.Spawn].Any(m => m.Name == "cone"))
            throw new FormatException("'spawn': velocity and cone both set the velocity, list one of them");
        if (stages[ParticleStage.Render].FirstOrDefault(m => m.Name is Ring or Wave) is not { } flat)
            return;
        var shape = flat.Name == Ring ? "width" : "rings";
        if (flat.Param(shape).Float <= 0f)
            throw new FormatException($"'render.{flat.Name}.{shape}' must be above 0");
        if (stages[ParticleStage.Spawn].Any(m => m.Name is "velocity" or "cone") || stages[ParticleStage.Update].Count > 0 || stages[ParticleStage.Collide].Count > 0)
            throw new FormatException($"'render.{flat.Name}' lies still on a surface: no spawn velocity or cone, no update and collide modules");
    }

    public static string StageKey(ParticleStage stage) => stage.ToString().ToLowerInvariant();
}

/// <summary>Where the hits of a list entry count. Same values as HIT_ON in particle_sim_hit.wgsl.</summary>
public enum HitSurface
{
    Any = 0,
    Ground = 1,
    /// <summary>The surface of the scene's <see cref="WaterPatch"/>.</summary>
    Water = 2,
}

/// <summary>An entry of a type's hit list: <paramref name="Count"/> particles of <paramref name="Type"/> per hit on <paramref name="On"/>.</summary>
public sealed record ParticleHit(ParticleType Type, int Count, HitSurface On = HitSurface.Any);

/// <summary>Definition of a built-in module: stage, name, parameters in file and code order.</summary>
public sealed record ParticleModuleDefinition(ParticleStage Stage, string Name, IReadOnlyList<(string Name, ParticleParamKind Kind)> Params, string Summary);

/// <summary>The built-in module library (docs/粒子系统.md lists the same table).</summary>
public static class ParticleModules
{
    public const float DefaultLifetime = 1f;
    public const float MaxLifetime = 60f;

    public static IReadOnlyList<ParticleModuleDefinition> All { get; } =
    [
        new(ParticleStage.Spawn, "lifetime", [("min", ParticleParamKind.Float), ("max", ParticleParamKind.Float)], "lifetime in seconds, uniform in [min, max]"),
        new(ParticleStage.Spawn, "size", [("min", ParticleParamKind.Float), ("max", ParticleParamKind.Float)], "size (streak width / sprite diameter) in meters"),
        new(ParticleStage.Spawn, "velocity", [("base", ParticleParamKind.Vec3), ("jitter", ParticleParamKind.Vec3)], "initial velocity base ± jitter per axis (m/s)"),
        new(ParticleStage.Spawn, "cone", [("min", ParticleParamKind.Float), ("max", ParticleParamKind.Float), ("inner", ParticleParamKind.Float), ("outer", ParticleParamKind.Float)], "initial speed in [min, max] (m/s) at inner to outer degrees from the surface normal (up for an emitter)"),
        new(ParticleStage.Spawn, "brightness", [("min", ParticleParamKind.Float), ("max", ParticleParamKind.Float)], "per-particle brightness multiplier"),
        new(ParticleStage.Update, "gravity", [("accel", ParticleParamKind.Vec3)], "constant acceleration (m/s²)"),
        new(ParticleStage.Update, "drag", [("rate", ParticleParamKind.Float)], "velocity decay toward 0, v *= exp(-rate dt)"),
        new(ParticleStage.Update, "wind", [("coupling", ParticleParamKind.Float)], "velocity pulled toward the air velocity of the scene wind volumes, 1/s"),
        new(ParticleStage.Update, "turbulence", [("strength", ParticleParamKind.Float), ("scale", ParticleParamKind.Float), ("speed", ParticleParamKind.Float)], "value-noise acceleration (m/s²), noise cell size (m), drift (1/s)"),
        new(ParticleStage.Collide, "depth", [("thickness", ParticleParamKind.Float), ("response", ParticleParamKind.Response)], "collision with the depth buffer: surfaces up to thickness m thick"),
        new(ParticleStage.Collide, "colliders", [("response", ParticleParamKind.Response)], "collision with the scene's particle colliders (planes, boxes, spheres)"),
        new(ParticleStage.Render, "streak", [("stretch", ParticleParamKind.Float), ("min_px", ParticleParamKind.Float), ("soft_depth", ParticleParamKind.Float), ("reactive", ParticleParamKind.Float)], "velocity-stretched line: length = speed x stretch (s)"),
        new(ParticleStage.Render, "sprite", [("min_px", ParticleParamKind.Float), ("soft_depth", ParticleParamKind.Float), ("reactive", ParticleParamKind.Float)], "camera-facing round dot"),
        new(ParticleStage.Render, ParticleType.Ring, [("width", ParticleParamKind.Float), ("min_px", ParticleParamKind.Float), ("soft_depth", ParticleParamKind.Float), ("reactive", ParticleParamKind.Float)], "ripple on the surface, growing to the particle size; width = line over radius"),
        new(ParticleStage.Render, ParticleType.Wave, [("rings", ParticleParamKind.Float), ("strength", ParticleParamKind.Float), ("soft_depth", ParticleParamKind.Float), ("reactive", ParticleParamKind.Float)], "rings of a drop on water, spreading to the particle size; they make the picture under them lighter and darker"),
        new(ParticleStage.Render, "light", [("row", ParticleParamKind.Row), ("brightness", ParticleParamKind.Float), ("phase_g", ParticleParamKind.Float), ("ambient", ParticleParamKind.Float)], "shared light sampling, palette ramp and fog"),
        new(ParticleStage.Render, "fade", [("in", ParticleParamKind.Float), ("out", ParticleParamKind.Float)], "fade in / out over these fractions of the lifetime"),
    ];

    public static bool TryGet(ParticleStage stage, string name, out ParticleModuleDefinition definition)
    {
        definition = All.FirstOrDefault(d => d.Stage == stage && d.Name == name)!;
        return definition != null;
    }

    public static IEnumerable<string> Names(ParticleStage stage) => All.Where(d => d.Stage == stage).Select(d => d.Name);
}
