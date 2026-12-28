using System.Numerics;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>The fog as the beams light it (froxel_inject.wgsl).</summary>
/// <param name="Scale">fog.albedo x fog.inscatter_scale; 0 = no fog.</param>
/// <param name="Sky">probe.sky_intensity: what is left of lights that follow the sky (<see cref="Light.FollowsSky"/>).</param>
public readonly record struct GiFog(float Scale, float Density, float HeightDensity, float HeightBase, float HeightFalloff, float Sky = 1f)
{
    /// <summary>In steps of 2%: weather moves the numbers in every frame, and a step that nobody sees need not start an update.</summary>
    public static GiFog From(in Atmosphere atmosphere, RenderSettings settings)
    {
        var sky = Step(atmosphere[AtmosphereField.ProbeSkyIntensity]);
        if (!settings.FogEnabled || !atmosphere.HasFog)
            return new GiFog(0f, 0f, 0f, 0f, 0f, sky);
        return new GiFog(Step(atmosphere[AtmosphereField.FogAlbedo] * atmosphere[AtmosphereField.FogInscatterScale]), Step(atmosphere[AtmosphereField.FogDensity]), Step(atmosphere[AtmosphereField.FogHeightDensity]), MathF.Round(atmosphere[AtmosphereField.FogHeightBase] * 16f) / 16f, Step(atmosphere[AtmosphereField.FogHeightFalloff]), sky);
    }

    private static float Step(float value) => value > 0f ? MathF.Pow(2f, MathF.Round(MathF.Log2(value) * 32f) / 32f) : 0f;
}

/// <summary>
/// The part of <see cref="VoxelGi"/> for lamps with a beam (<see cref="Light.HasBeam"/>): the light in the air of every brick
/// (voxel_beams.wgsl), and what the rays of the probes see of it on their way (probe_beams.wgsl).
/// </summary>
public sealed unsafe partial class VoxelGi
{
    /// <summary>Beams that count at the same time (GiUniforms.beams).</summary>
    public const int MaxBeams = 8;

    private readonly List<(float Strength, Light Light)> _beamLights = [];
    private readonly List<(string Name, float Share)> _beams = [];
    private WGPUBufferImpl* _air;
    private WGPUBufferImpl* _airSeen;
    private long _airBytes;
    private bool _hasManyBeams;

    /// <summary>The lamps whose beams the last <see cref="Prepare"/> or <see cref="PrepareChanges"/> took, and how much of them: their glow is not needed.</summary>
    public IReadOnlyList<(string Name, float Share)> Beams => _beams;

    /// <summary>The next update has light in the air.</summary>
    public bool HasBeams => _lit.BeamCount > 0;

    /// <summary>Bricks of the world: those of moving things come after them.</summary>
    private int AirBricks => (int)(_lit.Tops.X * _lit.Tops.Y * _lit.Tops.Z) * VoxelScene.TopBricks;

    private void TakeBeams(ref GiUniforms uniforms, List<Light> lights, in GiFog fog)
    {
        uniforms.Beams = default;
        uniforms.BeamCount = 0;
        (uniforms.BeamLow, uniforms.BeamHigh, uniforms.BeamScale) = (default, default, 0f);
        (uniforms.FogDensity, uniforms.FogHeightDensity, uniforms.FogHeightBase, uniforms.FogHeightFalloff) = (0f, 0f, 0f, 0f);
        _beams.Clear();
        _beamLights.Clear();
        var low = uniforms.VoxelOrigin;
        var high = low + new Vector3(uniforms.Tops.X, uniforms.Tops.Y, uniforms.Tops.Z) * VoxelScene.TopVoxels * uniforms.VoxelSize;
        var middle = (low + high) * 0.5f;
        foreach (var light in lights)
        {
            if (light.HasBeam && ProbeBaker.Luminous(light) > 0f && (_window == null || BeamShare(light, low) > 0f))
                _beamLights.Add((ProbeBaker.Luminous(light) / MathF.Max(Vector3.DistanceSquared(light.Position, middle), 1f), light));
        }
        if (_beamLights.Count > MaxBeams)
        {
            if (!_hasManyBeams)
                _log.WriteLine($"gi: {_beamLights.Count} lamps with a beam, the probes take the strongest {MaxBeams}; the others keep their glow");
            _hasManyBeams = true;
            _beamLights.Sort(static (a, b) => b.Strength.CompareTo(a.Strength));
            _beamLights.RemoveRange(MaxBeams, _beamLights.Count - MaxBeams);
        }
        // The lights of a streamed world come by distance from the camera: another order must not start an update.
        _beamLights.Sort(static (a, b) => string.CompareOrdinal(a.Light.Name, b.Light.Name));
        foreach (var (_, light) in _beamLights)
            _beams.Add((light.Name, _window == null ? 1f : BeamShare(light, low)));
        if (_beams.Count == 0 || fog.Scale <= 0f || (fog.Density <= 0f && fog.HeightDensity <= 0f))
            return;
        var (from, to) = (high, low);
        for (var i = 0; i < _beamLights.Count; i++)
        {
            var light = _beamLights[i].Light;
            light = light with { Intensity = light.Intensity * light.VolIntensity, Range = light.VolRange > 0f ? light.VolRange : light.Range };
            uniforms.Beams[i] = Reduce(light, 0f, NoRow) with { ShareOpen = _beams[i].Share };
            if (light.FollowsSky)
                uniforms.Beams[i].Luminous *= fog.Sky;
            var (first, last) = Reach(light);
            (from, to) = (Vector3.Min(from, first), Vector3.Max(to, last));
        }
        // Air where the world has nothing to light does not shine into it: a scene has no voxels out there either.
        if (_window?.Content is { } content)
            (low, high) = (Vector3.Max(low, content.Min), Vector3.Min(high, content.Max));
        (uniforms.BeamLow, uniforms.BeamHigh) = (Vector3.Max(from, low), Vector3.Min(to, high));
        uniforms.BeamCount = (uint)_beams.Count;
        uniforms.BeamScale = fog.Scale;
        (uniforms.FogDensity, uniforms.FogHeightDensity, uniforms.FogHeightBase, uniforms.FogHeightFalloff) = (fog.Density, fog.HeightDensity, fog.HeightBase, fog.HeightFalloff);
    }

    /// <summary>The box a point or spot light shines into.</summary>
    public static (Vector3 Low, Vector3 High) Reach(in Light light)
    {
        var range = light.Range > 0f ? MathF.Min(light.Range, 1e5f) : 1e5f;
        if (light.Type != LightType.Spot)
            return (light.Position - new Vector3(range), light.Position + new Vector3(range));
        var direction = Vector3.Normalize(light.Direction);
        var (low, high) = (light.Position, light.Position);
        for (var axis = 0; axis < 3; axis++)
        {
            low[axis] -= range * Along(-direction[axis], light.OuterConeAngle);
            high[axis] += range * Along(direction[axis], light.OuterConeAngle);
        }
        return (low, high);

        // Cosine between an axis and the nearest direction of the cone.
        static float Along(float cosine, float cone) => MathF.Max(MathF.Cos(MathF.Max(MathF.Acos(Math.Clamp(cosine, -1f, 1f)) - cone, 0f)), 0f);
    }

    private void PlanBeams(int traced, List<Work> plan)
    {
        if (!HasBeams)
            return;
        ReserveAir();
        plan.Add(new Work(Stage.Beams, 12, 0, AirBricks, 0));
        if (traced > 0)
            plan.Add(new Work(Stage.Fog, 13, 0, traced, 0));
    }

    /// <summary>Room for the light in the air, once a lamp has a beam.</summary>
    private void ReserveAir()
    {
        var (bricks, probes) = (AirBricks * 4L, _count * 16L);
        if (_airBytes >= bricks + probes)
            return;
        WGPU.BufferRelease(_air);
        WGPU.BufferRelease(_airSeen);
        CreateAir(bricks, probes);
        ReleaseGroups();
        CreateGroups();
        _log.WriteLine($"gi: room for the light of beams, {VideoBytes >> 20} MiB");
    }

    private void CreateAir(long bricks, long probes)
    {
        VideoBytes += bricks + probes - _airBytes;
        _airBytes = bricks + probes;
        _air = _gpu.CreateBuffer("gi.beam_light", (ulong)bricks, WGPU.WGPUBufferUsage_Storage);
        _airSeen = _gpu.CreateBuffer("gi.beams_seen", (ulong)probes, WGPU.WGPUBufferUsage_Storage);
    }
}
