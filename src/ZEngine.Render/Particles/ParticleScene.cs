using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Render;

public enum EmitterShape
{
    Point = 0,
    Box = 1,
    Disc = 2,
    Line = 3,
}

/// <summary>An emitter entity: where particles of a type spawn and how many per second.</summary>
public sealed record ParticleEmitter(string Name, string Type, EmitterShape Shape, Vector3 A, Vector3 B, float Rate, float Brightness)
{
    public const float NoFloor = -1e30f;
    /// <summary><see cref="Floor"/>: the particles live only above the top surface of the rain map. Same value as FLOOR_RAIN_MAP in particle_common.wgsl.</summary>
    public const float RainMapFloor = 1e30f;

    /// <summary>Height at which its particles end, seen by the camera or not.</summary>
    public float Floor { get; init; } = NoFloor;

    /// <summary>Up to how many times the counts of its type's hit list may spawn (<see cref="ParticlePass.SetHitScale"/>): so many times the slots.</summary>
    public int HitBlocks { get; init; } = 1;
}

public enum WindShape
{
    Box = 0,
    Sphere = 1,
}

/// <summary>A wind volume entity: a scene force field (air velocity plus gusts) read by the wind module.</summary>
public sealed record ParticleWind(string Name, WindShape Shape, Vector3 Center, Vector3 Extent, float Falloff, Vector3 Velocity, float Turbulence);

public enum ColliderKind
{
    Plane = 0,
    Box = 1,
    Sphere = 2,
}

/// <summary>A collider entity: analytic shape only particles collide with (the colliders module).</summary>
public sealed record ParticleCollider(string Name, ColliderKind Kind, Vector3 A, Vector3 B);

/// <summary>
/// The particle content of a scene (D23, docs/粒子系统.md 第 4 节): emitters, wind volumes and colliders from the scene's
/// <see cref="EmitterComponent"/>, <see cref="WindVolumeComponent"/> and <see cref="ParticleColliderComponent"/> entities
/// (named after them, in ordinal order), and the types the emitters use. Params:
/// <code>
/// particle.enabled = 0|1                     0 = no particles at all; without the key: 1 when the scene has an emitter
/// particle.types = &lt;folder&gt;                  .particle type texts of the rain emitters (<see cref="RainScene"/>), relative to the params file
/// </code>
/// </summary>
public sealed class ParticleScene
{
    public const string Prefix = "particle.";
    /// <summary>Most slots one type's pool may have: all its emitters together, with a hit list also the hit records and the slots of its types.</summary>
    public const int MaxSlotsPerType = 1 << 20;
    public const int MaxWinds = 64;
    public const int MaxColliders = 64;

    public required IReadOnlyDictionary<string, ParticleType> Types { get; init; }

    public required IReadOnlyList<ParticleEmitter> Emitters { get; init; }

    public IReadOnlyList<ParticleWind> Winds { get; init; } = [];

    public IReadOnlyList<ParticleCollider> Colliders { get; init; } = [];

    /// <summary>Run seed (ZTestbed --seed); mixed with each emitter name into the emitter seed.</summary>
    public ulong Seed { get; init; } = 1;

    /// <summary>Simulation frame the particle clock starts at (0 normally; tests start late to check long runs).</summary>
    public uint StartFrame { get; init; }

    /// <summary>Folder the generated WGSL is written to (derived data, e.g. out/particles); null = not written.</summary>
    public string? GeneratedDirectory { get; init; }

    /// <summary>Slots of an emitter: ceil(rate x max lifetime of its type); 0 when the rate is 0.</summary>
    public int Capacity(ParticleEmitter emitter) => (int)MathF.Ceiling(emitter.Rate * Types[emitter.Type].MaxLifetime);

    /// <summary>32-bit emitter seed: FNV-1a of the name, mixed with the run seed.</summary>
    public uint EmitterSeed(ParticleEmitter emitter) => SeedOf(emitter.Name);

    /// <summary>The same for the particles that <paramref name="hit"/> spawns where those of <paramref name="type"/> hit.</summary>
    public uint HitSeed(ParticleType type, ParticleHit hit) => SeedOf($"{type.Name}.{hit.Type.Name}");

    private uint SeedOf(string name)
    {
        var hash = Fnv1a64.Hash(name) ^ (Seed * 0x9E3779B97F4A7C15UL);
        return (uint)(hash ^ (hash >> 32));
    }

    /// <summary>
    /// Reads particle.enabled and the particle entities of <paramref name="scene"/>; null when the key is 0, or missing in a
    /// scene without emitters.
    /// Throws <see cref="FormatException"/> naming the key or entity.
    /// </summary>
    public static ParticleScene? Read(Scene scene, ParamFile file, ulong seed, string? generatedDirectory)
    {
        var reader = new ParamReader(file, Prefix);
        if (reader.Has("enabled"))
        {
            var enabled = reader.GetFloat("enabled");
            if (enabled != 0f && enabled != 1f)
                throw new FormatException("'particle.enabled' must be 0 or 1");
            if (enabled == 0f)
                return null;
        }
        // An emitter placed in the editor is seen without a line in the params; a params file shared by scenes without one adds nothing to them.
        else if (scene.Source?.Each<EmitterComponent>().Any() != true)
            return null;
        if (reader.Has("types"))
            reader.GetString("types");
        reader.EnsureAllRead();
        var types = new SortedDictionary<string, ParticleType>(StringComparer.Ordinal);
        var typePaths = new Dictionary<string, string>(StringComparer.Ordinal);
        var emitters = new List<ParticleEmitter>();
        foreach (var (entity, emitter) in scene.Source?.Each<EmitterComponent>() ?? [])
        {
            var type = FindType(scene, entity, emitter.Type, typePaths);
            if (!types.ContainsKey(type))
                types.Add(type, ParticleType.Load(typePaths[type]));
            emitters.Add(ReadEmitter(entity, emitter, type));
        }
        var winds = (scene.Source?.Each<WindVolumeComponent>() ?? []).Select(item => ReadWind(item.Entity, item.Component)).ToArray();
        var colliders = (scene.Source?.Each<ParticleColliderComponent>() ?? []).Select(item => ReadCollider(item.Entity, item.Component)).ToArray();
        if (winds.Length > MaxWinds || colliders.Length > MaxColliders)
            throw new FormatException($"particle: at most {MaxWinds} wind volumes and {MaxColliders} colliders");
        var particles = new ParticleScene { Types = types, Emitters = emitters, Winds = winds, Colliders = colliders, Seed = seed, GeneratedDirectory = generatedDirectory };
        particles.CheckCapacity();
        return particles;
    }

    /// <summary>Reads the scene's particles (<see cref="Read"/>) into <see cref="Scene.Particles"/> and logs a summary.</summary>
    public static void ApplyIfPresent(Scene scene, ParamFile file, ulong seed, string? generatedDirectory, TextWriter log)
    {
        var particles = Read(scene, file, seed, generatedDirectory);
        scene.Particles = particles;
        if (particles == null)
            return;
        var slots = particles.Emitters.Sum(particles.Capacity);
        log.WriteLine($"particles: {particles.Emitters.Count} emitter(s) of {particles.Types.Count} type(s) ({string.Join(", ", particles.Types.Keys)}), {slots} slot(s), {particles.Winds.Count} wind volume(s), {particles.Colliders.Count} collider(s)");
    }

    /// <summary>Throws when an emitter's type is missing or a type's pool would exceed <see cref="MaxSlotsPerType"/>.</summary>
    public void CheckCapacity()
    {
        foreach (var emitter in Emitters)
        {
            if (!Types.ContainsKey(emitter.Type))
                throw new FormatException($"emitter '{emitter.Name}': no particle type '{emitter.Type}'");
        }
        foreach (var group in Emitters.GroupBy(e => e.Type))
        {
            var hits = Types[group.Key].Hits;
            var slots = group.Sum(e => (long)Capacity(e));
            if (hits.Count > 0)
                slots *= 2 + hits.Sum(h => h.Count) * group.Max(e => e.HitBlocks);
            if (slots > MaxSlotsPerType)
                throw new FormatException($"particle type '{group.Key}': {slots} slots exceed {MaxSlotsPerType} (lower the emitter rates)");
        }
    }

    /// <summary>Name of a type file (its file name) after noting its path; two files of the same name cannot be used together.</summary>
    private static string FindType(Scene scene, ComposedEntity entity, string asset, Dictionary<string, string> paths)
    {
        if (asset.Length == 0)
            throw new FormatException($"{entity.Id}: emitter.type names no particle type");
        var name = Path.GetFileNameWithoutExtension(asset);
        var path = scene.ResolveAsset(asset);
        if (!paths.TryAdd(name, path) && paths[name] != path)
            throw new FormatException($"{entity.Id}: particle type '{name}' exists at {paths[name]} and {path}");
        return name;
    }

    private static ParticleEmitter ReadEmitter(ComposedEntity entity, EmitterComponent emitter, string type)
    {
        var b = emitter.Shape switch
        {
            EmitterShape.Box => entity.WorldExtent(emitter.Size * 0.5f),
            EmitterShape.Disc => new Vector3(emitter.Radius, 0f, 0f),
            EmitterShape.Line => Vector3.Transform(emitter.End, entity.World),
            _ => Vector3.Zero,
        };
        return new ParticleEmitter(entity.Name, type, emitter.Shape, entity.Position, b, emitter.Rate, emitter.Brightness);
    }

    private static ParticleWind ReadWind(ComposedEntity entity, WindVolumeComponent wind)
    {
        var extent = wind.Shape == WindShape.Box ? entity.WorldExtent(wind.Size * 0.5f) : new Vector3(wind.Radius, 0f, 0f);
        return new ParticleWind(entity.Name, wind.Shape, entity.Position, extent, wind.Falloff, wind.Velocity, wind.Turbulence);
    }

    private static ParticleCollider ReadCollider(ComposedEntity entity, ParticleColliderComponent collider)
    {
        var b = collider.Shape switch
        {
            ColliderKind.Plane => WorldNormal(entity, collider.Normal),
            ColliderKind.Box => entity.WorldExtent(collider.Size * 0.5f),
            _ => new Vector3(collider.Radius, 0f, 0f),
        };
        return new ParticleCollider(entity.Name, collider.Shape, entity.Position, b);
    }

    /// <summary>A plane normal of a component in world space, unit length; a zero vector is an error.</summary>
    internal static Vector3 WorldNormal(ComposedEntity entity, Vector3 normal)
    {
        if (normal.LengthSquared() < 1e-12f)
            throw new FormatException($"{entity.Id}: the plane normal must not be zero");
        return Vector3.Normalize(entity.WorldDirection(normal));
    }
}
