using System.Diagnostics;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Render;

/// <summary>
/// Loads the rain wetness of a scene (docs/雨淋潮湿.md): with rain.enabled = 1 builds the <see cref="RainMap"/> into
/// <see cref="Scene.Rain"/> and adds the eave drip emitters (<c>rain_drip_NN</c>, type rain.drip_type) and the falling
/// rain emitter (<c>rain_fall</c>, type rain.fall_type) to the scene particles. The renderer throttles them by the weather
/// (<see cref="Renderer.SetWeather"/>). Needs particle.enabled = 1 for the emitters; without it only the map is built.
/// </summary>
public static class RainScene
{
    public const string DripPrefix = "rain_drip_";
    public const string FallName = "rain_fall";
    /// <summary>Height (m) of the falling rain emitter above the highest surface.</summary>
    public const float FallHeight = 8f;
    /// <summary>Drip emitters of a streamed world, shared out among the eaves near the camera.</summary>
    public const int WorldDrips = RainMap.MaxEaves;
    /// <summary>Half extents (m) of the falling rain box of a streamed world and of rain.fall_follow; high, because a drop lives for some 12 m of fall.</summary>
    public static readonly Vector3 WorldFallExtent = new(16f, 8f, 16f);
    /// <summary>Middle of that box from the camera.</summary>
    public static readonly Vector3 WorldFallOffset = new(0f, 2f, 0f);

    public static void ApplyIfPresent(Scene scene, ParamFile file, string paramsDirectory, TextWriter log)
    {
        if (ReadSettings(file, scene.Source) is not { } settings)
            return;
        var start = Stopwatch.GetTimestamp();
        var map = RainMap.Build(scene, settings);
        scene.Rain = map;
        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        log.WriteLine($"rain: map {map.Width}x{map.Height} cells of {map.Cell:0.###} m, {map.Eaves.Count} eave(s), {ms:F1} ms");
        if (scene.Particles == null)
        {
            log.WriteLine("rain: particle.enabled is not 1, no eave drips or falling rain");
            return;
        }
        scene.Particles = AddEmitters(scene.Particles, map, settings, TypesDirectory(file, paramsDirectory));
    }

    /// <summary>What the rain map is built with: the rain.* keys and the puddle masks of the scene; null without rain.enabled.</summary>
    public static RainSettings? ReadSettings(ParamFile file, ComposedScene? source)
    {
        var settings = RainSettings.Read(file);
        if (!settings.Enabled)
            return null;
        settings.PuddleMasks = [.. (source?.Each<PuddleMaskComponent>() ?? []).Select(item => new Vector4(item.Entity.Position.X, item.Entity.Position.Z, item.Component.Radius, item.Component.Delta))];
        return settings;
    }

    private static string TypesDirectory(ParamFile file, string paramsDirectory)
    {
        if (!file.TryGetString(ParticleScene.Prefix + "types", out var types))
            throw new FormatException("rain: particle.types is required for the rain emitters");
        return Path.GetFullPath(Path.Combine(paramsDirectory, types));
    }

    /// <summary>The particle scene plus one line emitter per eave and the falling rain box (types loaded as needed).</summary>
    public static ParticleScene AddEmitters(ParticleScene particles, RainMap map, RainSettings settings, string typesDirectory)
    {
        var emitters = particles.Emitters.ToList();
        var types = new SortedDictionary<string, ParticleType>(particles.Types.ToDictionary(), StringComparer.Ordinal);
        if (settings.DripType.Length > 0 && settings.DripRate > 0f)
        {
            for (var i = 0; i < map.Eaves.Count; i++)
            {
                var eave = map.Eaves[i];
                emitters.Add(new ParticleEmitter($"{DripPrefix}{i:00}", settings.DripType, EmitterShape.Line, eave.A, eave.B, DripRate(eave.Length, settings), 1f));
            }
            EnsureType(types, settings.DripType, typesDirectory);
        }
        if (settings.FallType.Length > 0 && settings.FallRate > 0f && settings.FallFollow)
        {
            emitters.Add(FollowingFall(settings));
            EnsureType(types, settings.FallType, typesDirectory);
        }
        else if (settings.FallType.Length > 0 && settings.FallRate > 0f)
        {
            var top = map.Heights.Where(h => h > RainMap.Empty).DefaultIfEmpty(0f).Max() + FallHeight;
            var half = new Vector2(map.Width, map.Height) * (map.Cell * 0.5f);
            var center = map.Origin + half;
            // Spawned up-wind by the tilt (projection plane coordinates back to world at that height), so drops land over the map.
            emitters.Add(new ParticleEmitter(FallName, settings.FallType, EmitterShape.Box, new Vector3(center.X - top * map.Tilt.X, top, center.Y - top * map.Tilt.Y), new Vector3(half.X, 0.5f, half.Y), settings.FallRate, 1f));
            EnsureType(types, settings.FallType, typesDirectory);
        }
        return With(particles, emitters, types);
    }

    /// <summary>
    /// The same for a streamed world (<see cref="Scene.RainWindow"/>): emitters that <see cref="RainEmitters"/> places every
    /// frame. Without scene particles or rain keys nothing is added.
    /// </summary>
    public static void AddWorldEmitters(Scene scene, ParamFile file, string paramsDirectory, TextWriter log)
    {
        if (scene.RainWindow == null)
            return;
        if (scene.Particles == null)
        {
            log.WriteLine("rain: particle.enabled is not 1, no eave drips or falling rain");
            return;
        }
        var settings = RainSettings.Read(file);
        var emitters = scene.Particles.Emitters.ToList();
        var types = new SortedDictionary<string, ParticleType>(scene.Particles.Types.ToDictionary(), StringComparer.Ordinal);
        if (settings.DripType.Length > 0 && settings.DripRate > 0f)
        {
            for (var i = 0; i < WorldDrips; i++)
                emitters.Add(new ParticleEmitter($"{DripPrefix}{i:00}", settings.DripType, EmitterShape.Line, Vector3.Zero, Vector3.Zero, DripRate(RainMap.EaveBlock, settings), 1f));
            EnsureType(types, settings.DripType, TypesDirectory(file, paramsDirectory));
        }
        if (settings.FallType.Length > 0 && settings.FallRate > 0f)
        {
            emitters.Add(FollowingFall(settings));
            EnsureType(types, settings.FallType, TypesDirectory(file, paramsDirectory));
        }
        scene.Particles = With(scene.Particles, emitters, types);
    }

    /// <summary>The falling rain that <see cref="RainEmitters"/> keeps around the camera.</summary>
    private static ParticleEmitter FollowingFall(RainSettings settings) => new(FallName, settings.FallType, EmitterShape.Box, WorldFallOffset, WorldFallExtent, settings.FallRate, 1f) { Floor = ParticleEmitter.RainMapFloor };

    /// <summary>Drips per second of an eave at full wetness.</summary>
    internal static float DripRate(float length, RainSettings settings) => MathF.Max(length * settings.DripRate, 0.5f);

    private static ParticleScene With(ParticleScene particles, List<ParticleEmitter> emitters, SortedDictionary<string, ParticleType> types)
    {
        var result = new ParticleScene { Types = types, Emitters = emitters, Winds = particles.Winds, Colliders = particles.Colliders, Seed = particles.Seed, GeneratedDirectory = particles.GeneratedDirectory };
        result.CheckCapacity();
        return result;
    }

    private static void EnsureType(SortedDictionary<string, ParticleType> types, string name, string directory)
    {
        if (types.ContainsKey(name))
            return;
        var path = Path.Combine(directory, name + ParticleType.Extension);
        if (!File.Exists(path))
            throw new FormatException($"rain: particle type '{name}' not found ({path})");
        types[name] = ParticleType.Load(path);
    }
}
