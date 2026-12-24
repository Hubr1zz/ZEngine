using System.Diagnostics;
using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>
/// CPU probe bake (D22). A grid over the scene bounds; per probe <see cref="RenderSettings.ProbeRays"/> Fibonacci-sphere
/// rays turned by a fixed per-probe rotation (hash of the probe index, no randomness). Hit radiance is scalar luminance in
/// raw physical units (no exposure): emissive = sky_radiance x luminance(emissive color), back face of a one-sided
/// triangle = 0, surface = albedo / π x (E_direct + E_indirect_prev). Light from the sky is summed on its own through all
/// bounces for a sky_radiance of 1 (<see cref="ProbeVolume.Sky"/>): miss = luminance(clear.color), sky panels =
/// luminance(emissive color). E_direct is as in lighting.wgsl (shadow rays instead of shadow maps, main light cookie at openness 1 / 0) and
/// E_indirect_prev = irradiance of the previous iteration's grid (validity-weighted trilinear). Monte Carlo projection
/// onto L1 with weight 4π / rays. The first iteration also finds how far each probe sees along the axes
/// (<see cref="ProbeVolume.Walls"/>), and neither the denoising nor the lookups of later iterations pass through walls.
/// After every iteration the coefficients are denoised (<see cref="Smooth"/>), so the next iteration reads the smoothed
/// grid too. Probes run in parallel, each with a fixed summation order: the result is
/// bit-identical between runs. With probe.max_spacing above probe.spacing only the probes of a graded grid are traced
/// (<see cref="ProbeBricks"/>: dense along surfaces, sparse in open air); the others are interpolated from them after every
/// iteration, and the result is an ordinary dense grid.
/// </summary>
public static class ProbeBaker
{
    /// <summary>The grid extends this far past the scene bounds on every side (meters).</summary>
    public const float GridPadding = 0.5f;

    /// <summary>
    /// A probe whose rays hit back faces of one-sided triangles more often than this is inside geometry (validity 0). Low:
    /// one on the outer edge of a building sees the inside of its walls with a quarter of the rays or fewer, and has the
    /// light of the sky.
    /// </summary>
    public const float BackFaceLimit = 0.05f;

    /// <summary>The same with the back faces of two-sided triangles counted too: those are seen from the air as well.</summary>
    public const float AnyBackFaceLimit = 0.25f;

    /// <summary>Indirect lookups at a hit point start this far along its normal (meters), like probe.normal_bias in the picture.</summary>
    public const float IndirectOffset = 0.3f;

    /// <summary>Highest albedo after probe.albedo_scale (keeps every bounce losing energy).</summary>
    public const float MaxAlbedo = 0.95f;

    /// <summary>Most texels along one axis (wgpu default maxTextureDimension3D).</summary>
    public const int MaxAxisCount = 2048;

    /// <summary>
    /// A point / spot light without a range is skipped where its intensity / d² falls below this share of the brightest
    /// light's value at 1 m (its contribution there is negligible; saves the shadow ray).
    /// </summary>
    public const float CullShare = 1e-3f;

    private const float ShadowOffset = 2e-3f;
    private const float RayLength = 1e5f;

    /// <summary>What a light gives the probes: a glow (<see cref="Light.IsGlow"/>) gives nothing.</summary>
    public static float Luminous(in Light light) => light.IsGlow ? 0f : ColorMath.Luminance(light.Color) * light.Intensity;

    /// <summary>
    /// Bounds the probe grid covers: every drawn instance except emissive ones and dressing foliage (sky backdrops can be hundreds of meters
    /// away and would stretch the grid); all instances when every instance is emissive.
    /// </summary>
    public static (Vector3 Min, Vector3 Max) ProbeBounds(Scene scene)
    {
        if (scene.Instances.All(instance => scene.Materials[instance.MaterialIndex].Emissive))
            return scene.ComputeBounds();
        // Dressing foliage is not baked (TriangleBvh) and must not move the grid either.
        return scene.ComputeBounds(instance => !scene.Materials[instance.MaterialIndex].Emissive && !scene.Materials[instance.MaterialIndex].Foliage);
    }

    /// <summary>
    /// Grid over <paramref name="bounds"/> + padding; the spacing grows until the count fits <paramref name="maxCount"/> and
    /// every axis fits a 3D texture of <see cref="MaxAxisCount"/> texels (<see cref="ProbeVolume.Layers"/> along z).
    /// </summary>
    public static ProbeVolume CreateGrid((Vector3 Min, Vector3 Max) bounds, float spacing, int maxCount, TextWriter? log)
    {
        var origin = bounds.Min - new Vector3(GridPadding);
        var extent = bounds.Max - bounds.Min + new Vector3(2f * GridPadding);
        var requested = spacing;
        while (true)
        {
            var x = Steps(extent.X, spacing);
            var y = Steps(extent.Y, spacing);
            var z = Steps(extent.Z, spacing);
            var count = (long)x * y * z;
            var longest = Math.Max(x, Math.Max(y, z * ProbeVolume.Layers));
            if (count <= maxCount && longest <= MaxAxisCount)
            {
                if (spacing != requested)
                    log?.WriteLine($"probes: {requested:0.###} m spacing exceeds probe.max_count {maxCount} or {MaxAxisCount} probes per axis; using {spacing:0.###} m");
                return new ProbeVolume(origin, spacing, x, y, z);
            }
            spacing *= MathF.Max(1.01f, MathF.Max(MathF.Cbrt((float)count / maxCount), (float)longest / MaxAxisCount));
        }
    }

    private static int Steps(float extent, float spacing) => (int)MathF.Ceiling(extent / spacing - 1e-4f) + 1;

    /// <summary>Bakes the probe grid of <paramref name="scene"/> (its lights, materials and palette rows).</summary>
    /// <param name="cancel">Stops a bake in the background: checked before every chunk of probes, and the bake then throws <see cref="OperationCanceledException"/>.</param>
    public static ProbeVolume Bake(Scene scene, RenderSettings settings, TextWriter? log = null, CancellationToken cancel = default)
    {
        var start = Stopwatch.GetTimestamp();
        var bvh = TriangleBvh.FromScene(scene);
        var levels = ProbeBricks.LevelsFor(settings.ProbeSpacing, settings.ProbeMaxSpacing);
        ProbeVolume volume;
        if (levels > 1)
            volume = ProbeBricks.CreateGrid(ProbeBounds(scene), settings.ProbeSpacing, levels, settings.ProbeMaxCount, bvh, log);
        else
            volume = CreateGrid(ProbeBounds(scene), settings.ProbeSpacing, settings.ProbeMaxCount, log);
        var count = volume.Bricks?.Baked.Length ?? volume.Count;
        var graded = "";
        if (volume.Bricks != null)
            graded = $", {count} of them baked in {levels} densities";
        log?.WriteLine($"probes: baking (this blocks the window) … {volume.DimX}x{volume.DimY}x{volume.DimZ} probes{graded} x {settings.ProbeRays} rays x {Math.Max(settings.ProbeBounces, 1)} bounce(s)");
        Bake(scene, settings, bvh, volume, cancel);
        var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        var rays = (long)count * settings.ProbeRays * Math.Max(settings.ProbeBounces, 1);
        log?.WriteLine($"probes: baked {volume.DimX}x{volume.DimY}x{volume.DimZ} ({volume.Count}{graded}) in {seconds:F2} s, {rays} rays ({bvh.TriangleCount} triangles, spacing {volume.Spacing:0.###} m)");
        return volume;
    }

    /// <summary>Fills <paramref name="volume"/>, a grid over all or a part of the geometry in <paramref name="bvh"/>, with the lights and materials of <paramref name="scene"/>.</summary>
    /// <param name="last">The probes the last bounce is wanted for, a part of the baked ones: the others only feed it and end up without light. Null = all.</param>
    /// <param name="maxLights">Lights after this many are left out, as in the picture of a whole scene.</param>
    public static void Bake(Scene scene, RenderSettings settings, TriangleBvh bvh, ProbeVolume volume, CancellationToken cancel = default, int[]? last = null, int maxLights = Scene.MaxLights)
    {
        var bricks = volume.Bricks;
        var context = new BakeContext(scene, settings, bvh, volume, maxLights);
        if (context.HasTwoStates)
            volume.SplitStates();
        var bounces = Math.Max(settings.ProbeBounces, 1);
        Coefficients? previous = null;
        var scratch = new Scratch?[WorkerPool.Shared.Threads];
        for (var bounce = 0; bounce < bounces; bounce++)
        {
            var isLast = bounce == bounces - 1;
            var target = new Coefficients(volume.ShOpen, volume.ShClosed, volume.Sky);
            if (!isLast)
                target = Coefficients.Create(volume);
            var probes = bricks?.Baked;
            if (isLast && last != null)
                probes = last;
            WorkerPool.Shared.Run(new BakeJob(context, new BouncePass(bounce, isLast, previous, target), scratch, settings.ProbeRays, probes, cancel), probes?.Length ?? volume.Count, 16);
            if (bounce == 0 || isLast)
                bricks?.ExpandAux(volume);
            Denoise(volume, target.Open);
            if (context.HasTwoStates)
                Denoise(volume, target.Closed);
            Denoise(volume, target.Sky);
            previous = target;
        }
    }

    /// <summary>
    /// <see cref="Smooth"/>, in a graded grid over the interpolated probes too; these are then interpolated again, so that
    /// they always follow from the baked ones alone (the cache stores only those).
    /// </summary>
    private static void Denoise(ProbeVolume volume, float[] sh)
    {
        volume.Bricks?.Expand(volume, sh);
        Smooth(volume, sh);
        volume.Bricks?.Expand(volume, sh);
    }

    /// <summary>
    /// Denoises L1 coefficients <paramref name="sh"/> of <paramref name="volume"/> in place (Monte Carlo variance from small
    /// bright sky openings shows as blotches at the grid scale): one separable [1, 2, 1] pass per axis, each neighbor
    /// weighted by its validity and the weights renormalized; one behind a wall counts as missing. Invalid probes neither
    /// contribute nor change; grid edges use the neighbors that exist. A constant field over the valid probes stays constant. Deterministic (per-probe sums in a
    /// fixed order).
    /// </summary>
    public static void Smooth(ProbeVolume volume, float[] sh)
    {
        var temp = new float[sh.Length];
        SmoothAxis(volume, sh, temp, 0);
        SmoothAxis(volume, temp, sh, 1);
        SmoothAxis(volume, sh, temp, 2);
        temp.CopyTo(sh, 0);
    }

    private static void SmoothAxis(ProbeVolume volume, float[] source, float[] target, int axis)
    {
        var stride = axis switch { 0 => 1, 1 => volume.DimX, _ => volume.DimX * volume.DimY };
        var dim = axis switch { 0 => volume.DimX, 1 => volume.DimY, _ => volume.DimZ };
        WorkerPool.Shared.Run(new SmoothJob(volume, source, target, stride, dim, axis), volume.Count, 1024);
    }

    /// <summary>One <see cref="SmoothAxis"/> pass over probes [start, end); each probe writes only its own coefficients.</summary>
    private readonly struct SmoothJob(ProbeVolume volume, float[] source, float[] target, int stride, int dim, int axis) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            for (var index = start; index < end; index++)
                SmoothProbe(index);
        }

        private void SmoothProbe(int index)
        {
            var offset = index * ProbeVolume.Coefficients;
            if (!volume.IsValid(index))
            {
                Array.Copy(source, offset, target, offset, ProbeVolume.Coefficients);
                return;
            }
            var coordinate = index / stride % dim;
            var hasLow = coordinate > 0 && volume.IsValid(index - stride) && volume.IsOpenBetween(index - stride, index, axis);
            var hasHigh = coordinate < dim - 1 && volume.IsValid(index + stride) && volume.IsOpenBetween(index, index + stride, axis);
            var weight = 2f + (hasLow ? 1f : 0f) + (hasHigh ? 1f : 0f);
            for (var c = 0; c < ProbeVolume.Coefficients; c++)
            {
                var sum = 2f * source[offset + c];
                if (hasLow)
                    sum += source[offset - stride * ProbeVolume.Coefficients + c];
                if (hasHigh)
                    sum += source[offset + stride * ProbeVolume.Coefficients + c];
                target[offset + c] = sum / weight;
            }
        }
    }

    /// <summary>Bakes probes [start, end) of one pass (positions in <c>baked</c>, null = every probe) with the scratch buffers of the executing worker.</summary>
    private readonly struct BakeJob(BakeContext context, BouncePass pass, Scratch?[] scratch, int rays, int[]? baked, CancellationToken cancel) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            cancel.ThrowIfCancellationRequested();
            var local = scratch[worker] ??= new Scratch(rays, context.Lights.Length);
            for (var i = start; i < end; i++)
                context.BakeProbe(baked?[i] ?? i, pass, local);
        }
    }

    /// <summary>The three grids of a bake iteration (<see cref="ProbeVolume.ShOpen"/>, <see cref="ProbeVolume.ShClosed"/>, <see cref="ProbeVolume.Sky"/>); closed is open while the louver makes no difference.</summary>
    private sealed record Coefficients(float[] Open, float[] Closed, float[] Sky)
    {
        public static Coefficients Create(ProbeVolume volume)
        {
            var size = volume.Count * ProbeVolume.Coefficients;
            var open = new float[size];
            return new Coefficients(open, volume.HasTwoStates ? new float[size] : open, new float[size]);
        }
    }

    /// <summary>One bake iteration: where the previous grid is read from and where this one is written.</summary>
    private sealed record BouncePass(int Bounce, bool IsLast, Coefficients? Previous, Coefficients Target);

    /// <summary>Light along a ray or at a point: from lights and lamps with the louver open and closed, and from a sky of radiance 1.</summary>
    private readonly record struct Radiance(float Open, float Closed, float Sky);

    /// <summary>Per-worker buffers.</summary>
    private sealed class Scratch(int rays, int lights)
    {
        public Vector3[] Directions { get; } = new Vector3[rays];

        public float[] LightRadiance { get; } = new float[lights];
    }

    /// <summary>A light reduced to what the bake needs; beyond <c>CullDistanceSquared</c> it is skipped (see <see cref="CullShare"/>).</summary>
    private readonly record struct BakeLight(LightType Type, Vector3 Position, Vector3 Direction, float Luminous, float Range, float InnerCos, float OuterCos, bool IsMain, bool IsSky, int BounceRow, float CullDistanceSquared);

    private sealed class BakeContext
    {
        private readonly TriangleBvh _bvh;
        private readonly ProbeVolume _volume;
        private readonly Vector3[] _fibonacci;
        private readonly float[] _albedo;
        private readonly float[] _emission;
        private readonly float[] _skyEmission;
        private readonly bool[] _emissive;
        private readonly float _skyRadiance;
        private readonly float _missRadiance;
        private readonly float _aoRadius;
        private readonly Matrix4x4 _lightRotation;
        private readonly float _cookieTexelsPerMeter;
        private readonly float _cookiePeriod;
        private readonly bool _hasBounceRows;

        public BakeContext(Scene scene, RenderSettings settings, TriangleBvh bvh, ProbeVolume volume, int maxLights)
        {
            _bvh = bvh;
            _volume = volume;
            _fibonacci = FibonacciSphere(settings.ProbeRays);
            _aoRadius = settings.ProbeAoRadius;
            _skyRadiance = settings.ProbeSkyRadiance;
            _missRadiance = ColorMath.Luminance(settings.ClearColor);
            var materials = scene.Materials;
            _albedo = new float[materials.Count];
            _emission = new float[materials.Count];
            _skyEmission = new float[materials.Count];
            _emissive = new bool[materials.Count];
            for (var i = 0; i < materials.Count; i++)
            {
                var material = materials[i];
                _albedo[i] = MathF.Min(ColorMath.Luminance(material.AverageColor) * settings.ProbeAlbedoScale, MaxAlbedo);
                _emissive[i] = material.Emissive;
                var emission = ColorMath.Luminance(material.EmissiveColor ?? material.AverageColor);
                if (material.EmissiveKind == EmissiveKind.Sky)
                    _skyEmission[i] = emission;
                else
                    _emission[i] = emission * _skyRadiance;
            }

            var count = Math.Min(scene.Lights.Count, maxLights);
            var main = ShadowSetup.FindMainLight(scene.Lights, count);
            var brightest = 0f;
            for (var i = 0; i < count; i++)
                brightest = MathF.Max(brightest, Luminous(scene.Lights[i]));
            var cutoff = CullShare * brightest;
            Lights = new BakeLight[count];
            for (var i = 0; i < count; i++)
            {
                var light = scene.Lights[i];
                var row = -1;
                if (light.BounceRow.Length > 0 && scene.PaletteOpen.FindRow(light.BounceRow) is { } paletteRow)
                    row = paletteRow.Index;
                _hasBounceRows |= row >= 0;
                var luminous = Luminous(light);
                // intensity / d² < cutoff beyond d² = intensity / cutoff; lights with a range end at their range window.
                var cullDistanceSquared = float.PositiveInfinity;
                if (light.Type != LightType.Directional && light.Range <= 0f && cutoff > 0f)
                    cullDistanceSquared = luminous / cutoff;
                Lights[i] = new BakeLight(light.Type, light.Position, Vector3.Normalize(light.Direction), luminous, light.Range, MathF.Cos(light.InnerConeAngle), MathF.Cos(light.OuterConeAngle), i == main, light.FollowsSky && i != main && _skyRadiance > 0f, row, cullDistanceSquared);
            }
            HasTwoStates = settings.ProbeSunApart && main >= 0;
            _lightRotation = Matrix4x4.Identity;
            if (main >= 0)
                _lightRotation = ShadowSetup.LightRotation(Lights[main].Direction);
            _cookieTexelsPerMeter = Cookies.Size / settings.CookieWorldSize;
            _cookiePeriod = settings.CookieLouverPeriod;
        }

        public BakeLight[] Lights { get; }

        private static float Luminous(in Light light) => ProbeBaker.Luminous(light);

        /// <summary>The main light can be shut out (<see cref="RenderSettings.ProbeSunApart"/>): open and closed states differ.</summary>
        public bool HasTwoStates { get; }

        public Scratch BakeProbe(int index, BouncePass pass, Scratch scratch)
        {
            // Probes inside geometry (validity from iteration 0) are never read: later iterations leave them zero.
            if (pass.Bounce > 0 && !_volume.IsValid(index))
                return scratch;
            var origin = _volume.Position(index);
            var rays = _fibonacci.Length;
            var rotation = _volume.Bricks == null ? ProbeRotation(index) : ProbeRotation(origin, _volume.Spacing);
            var directions = scratch.Directions;
            for (var r = 0; r < rays; r++)
                directions[r] = Vector3.Normalize(Vector3.Transform(_fibonacci[r], rotation));
            var lightRadiance = scratch.LightRadiance;
            Array.Clear(lightRadiance);

            Span<float> open = stackalloc float[ProbeVolume.Coefficients];
            Span<float> closed = stackalloc float[ProbeVolume.Coefficients];
            Span<float> sky = stackalloc float[ProbeVolume.Coefficients];
            open.Clear();
            closed.Clear();
            sky.Clear();
            var backFaces = 0;
            var solid = 0;
            var blocked = 0;
            var radianceSum = 0f;
            for (var r = 0; r < rays; r++)
            {
                var direction = directions[r];
                var radiance = Trace(origin, direction, pass, lightRadiance, ref backFaces, ref solid, ref blocked);
                radianceSum += radiance.Open + radiance.Sky * _skyRadiance;
                Accumulate(open, radiance.Open, direction);
                Accumulate(closed, radiance.Closed, direction);
                Accumulate(sky, radiance.Sky, direction);
            }
            var weight = 4f * MathF.PI / rays;
            var offset = index * ProbeVolume.Coefficients;
            for (var c = 0; c < ProbeVolume.Coefficients; c++)
            {
                pass.Target.Open[offset + c] = open[c] * weight;
                pass.Target.Closed[offset + c] = closed[c] * weight;
                pass.Target.Sky[offset + c] = sky[c] * weight;
            }

            var aux = index * ProbeVolume.AuxBytes;
            if (pass.Bounce == 0)
            {
                _volume.Aux[aux] = ToByte(1f - blocked / (float)rays);
                var isInside = solid > BackFaceLimit * rays || backFaces > AnyBackFaceLimit * rays;
                var walls = isInside ? 0 : FindWalls(origin);
                _volume.Aux[aux + 1] = walls == 0 ? (byte)0 : (byte)255;
                _volume.Walls[index] = walls;
            }
            if (pass.IsLast && _hasBounceRows)
                WriteBounceRow(aux, lightRadiance, radianceSum);
            return scratch;
        }

        /// <summary><see cref="ProbeVolume.Walls"/> of a probe; 0 when it lies on a surface, where it would see both sides.</summary>
        private uint FindWalls(Vector3 origin)
        {
            var walls = 0;
            for (var axis = 0; axis < 3; axis++)
            {
                var direction = Vector3.Zero;
                direction[axis] = 1f;
                var (high, low) = (Sight(origin, direction), Sight(origin, -direction));
                if (high < 0 || low < 0)
                    return 0;
                walls |= (high | low << 5) << 10 * axis;
            }
            return (uint)walls;
        }

        /// <summary>How far the next wall is (<see cref="ProbeVolume.Walls"/>); 0 when the ray starts inside one, -1 when it starts on one.</summary>
        private int Sight(Vector3 origin, Vector3 direction)
        {
            // A little farther than the next probe: a floor in the plane of its probes is a wall.
            var margin = _volume.Spacing * 0.001f;
            if (!_bvh.Intersect(origin - direction * margin, direction, _volume.Spacing + 2f * margin, out var hit))
                return ProbeVolume.NoWall;
            var distance = hit.Distance - margin;
            if (distance < margin)
                return -1;
            if (hit.BackFace && !_bvh.Triangle(hit.Triangle).DoubleSided)
                return 0;
            return Math.Min((int)MathF.Ceiling(distance / _volume.Spacing * ProbeVolume.SightSteps), ProbeVolume.SightSteps);
        }

        /// <summary>Light with a bounce row that contributes most of this probe's light, and its share under a sky of probe.sky_radiance.</summary>
        private void WriteBounceRow(int aux, float[] lightRadiance, float radianceSum)
        {
            var best = -1;
            for (var i = 0; i < Lights.Length; i++)
            {
                if (Lights[i].BounceRow < 0)
                    continue;
                if (best < 0 || lightRadiance[i] > lightRadiance[best])
                    best = i;
            }
            if (best < 0 || radianceSum <= 0f)
                return;
            _volume.Aux[aux + 2] = (byte)Lights[best].BounceRow;
            _volume.Aux[aux + 3] = ToByte(lightRadiance[best] / radianceSum);
        }

        private Radiance Trace(Vector3 origin, Vector3 direction, BouncePass pass, float[] lightRadiance, ref int backFaces, ref int solid, ref int blocked)
        {
            if (!_bvh.Intersect(origin, direction, RayLength, out var hit))
                return new Radiance(0f, 0f, _missRadiance);
            if (hit.Distance < _aoRadius)
                blocked++;
            if (hit.BackFace)
                backFaces++;
            var triangle = _bvh.Triangle(hit.Triangle);
            if (hit.BackFace && !triangle.DoubleSided)
            {
                solid++;
                return default;
            }
            var material = triangle.Material;
            if (_emissive[material])
                return new Radiance(_emission[material], _emission[material], _skyEmission[material]);
            var normal = _bvh.GeometricNormal(hit.Triangle);
            if (hit.BackFace)
                normal = -normal;
            var point = origin + direction * hit.Distance;
            var reflect = _albedo[material] / MathF.PI;
            var direct = DirectLight(point, normal, reflect, lightRadiance);
            var indirect = default(Radiance);
            if (pass.Previous != null)
                indirect = SampleIrradiance(pass.Previous, point, normal, direction);
            return new Radiance(reflect * (direct.Open + indirect.Open), reflect * (direct.Closed + indirect.Closed), reflect * (direct.Sky + indirect.Sky));
        }

        /// <summary>
        /// Direct irradiance at a surface point for the open and closed louver; that of lights that follow the sky counts as
        /// light of a sky of radiance 1, so that the picture dims both alike. Adds each light's reflected open-state
        /// radiance (x <paramref name="reflect"/>) to <paramref name="lightRadiance"/>.
        /// </summary>
        private Radiance DirectLight(Vector3 point, Vector3 normal, float reflect, float[] lightRadiance)
        {
            var start = point + normal * ShadowOffset;
            var open = 0f;
            var closed = 0f;
            var sky = 0f;
            for (var i = 0; i < Lights.Length; i++)
            {
                ref readonly var light = ref Lights[i];
                if (light.Luminous <= 0f)
                    continue;
                Vector3 toLight;
                var distance = RayLength;
                var attenuation = 1f;
                if (light.Type == LightType.Directional)
                {
                    toLight = -light.Direction;
                }
                else
                {
                    var offset = light.Position - point;
                    var distanceSquared = MathF.Max(offset.LengthSquared(), 1e-4f);
                    if (distanceSquared > light.CullDistanceSquared)
                        continue;
                    distance = MathF.Sqrt(distanceSquared);
                    toLight = offset / distance;
                    attenuation = RangeWindow(distance, light.Range) / distanceSquared;
                    if (light.Type == LightType.Spot)
                        attenuation *= SmoothStep(light.OuterCos, light.InnerCos, Vector3.Dot(-toLight, light.Direction));
                }
                var ndl = Vector3.Dot(normal, toLight);
                if (ndl <= 0f || attenuation <= 0f)
                    continue;
                if (_bvh.Occluded(start, toLight, distance - ShadowOffset))
                    continue;
                var irradiance = light.Luminous * attenuation * ndl;
                if (light.IsSky)
                {
                    sky += irradiance / _skyRadiance;
                    lightRadiance[i] += irradiance * reflect;
                    continue;
                }
                var cookieOpen = 1f;
                var cookieClosed = 1f;
                if (light.IsMain && HasTwoStates)
                {
                    cookieOpen = LouverCookie(point, 1f);
                    cookieClosed = LouverCookie(point, 0f);
                }
                open += irradiance * cookieOpen;
                closed += irradiance * cookieClosed;
                lightRadiance[i] += irradiance * cookieOpen * reflect;
            }
            return new Radiance(open, closed, sky);
        }

        /// <summary>CPU mirror of the main light branch of cookie() in scene_common.wgsl at a given louver openness.</summary>
        private float LouverCookie(Vector3 point, float openness)
        {
            var y = Vector3.Transform(point, _lightRotation).Y * _cookieTexelsPerMeter;
            var phase = y - MathF.Floor(y / _cookiePeriod) * _cookiePeriod;
            return Cookies.LouverValue(phase, _cookiePeriod, openness * _cookiePeriod);
        }

        /// <summary>
        /// Trilinear irradiance of a grid at a surface point with normal <paramref name="n"/> that a ray along
        /// <paramref name="direction"/> hit, 0 when no corner is valid and in sight. Corners behind the surface or a wall hardly count, as in sample_probes of scene_common.wgsl.
        /// </summary>
        private Radiance SampleIrradiance(Coefficients grid, Vector3 point, Vector3 n, Vector3 direction)
        {
            var g = (point + n * IndirectOffset - _volume.Origin) / _volume.Spacing - direction * ProbeVolume.ViewBias;
            Span<int> probes = stackalloc int[8];
            Span<float> weights = stackalloc float[8];
            var count = 0;
            var x0 = Base(g.X, _volume.DimX, out var fx);
            var y0 = Base(g.Y, _volume.DimY, out var fy);
            var z0 = Base(g.Z, _volume.DimZ, out var fz);
            var hidden = _volume.HiddenCorners(x0, y0, z0, new Vector3(x0 + fx, y0 + fy, z0 + fz));
            var total = 0f;
            for (var corner = 0; corner < 8; corner++)
            {
                var dx = corner & 1;
                var dy = (corner >> 1) & 1;
                var dz = (corner >> 2) & 1;
                var x = Math.Min(x0 + dx, _volume.DimX - 1);
                var y = Math.Min(y0 + dy, _volume.DimY - 1);
                var z = Math.Min(z0 + dz, _volume.DimZ - 1);
                var index = _volume.Index(x, y, z);
                if (!_volume.IsValid(index))
                    continue;
                var w = CornerWeight(dx, fx) * CornerWeight(dy, fy) * CornerWeight(dz, fz);
                if (w <= 0f)
                    continue;
                w *= ProbeVolume.InFront(Vector3.Dot(_volume.Position(x, y, z) - point, n) / _volume.Spacing);
                if ((hidden >> corner & 1) != 0)
                    w *= ProbeVolume.Hidden;
                if ((hidden >> corner + 8 & 1) != 0)
                    w *= ProbeVolume.Walled;
                probes[count] = index;
                weights[count++] = w;
                total += w;
            }
            // Only hidden corners are left: they may be on the other side of a wall, and what they add spreads with the bounces.
            if (total < 1e-8f)
                return default;
            var open = Irradiance(grid.Open, probes[..count], weights, total, n);
            var closed = open;
            if (HasTwoStates)
                closed = Irradiance(grid.Closed, probes[..count], weights, total, n);
            return new Radiance(open, closed, Irradiance(grid.Sky, probes[..count], weights, total, n));
        }

        private static float Irradiance(float[] sh, ReadOnlySpan<int> probes, ReadOnlySpan<float> weights, float total, Vector3 n)
        {
            Span<float> sum = stackalloc float[ProbeVolume.Coefficients];
            sum.Clear();
            for (var i = 0; i < probes.Length; i++)
            {
                for (var c = 0; c < ProbeVolume.Coefficients; c++)
                    sum[c] += sh[probes[i] * ProbeVolume.Coefficients + c] * weights[i];
            }
            for (var c = 0; c < ProbeVolume.Coefficients; c++)
                sum[c] /= total;
            return ProbeVolume.Irradiance(sum, n);
        }

        private static float CornerWeight(int side, float fraction) => side == 1 ? fraction : 1f - fraction;

        private static int Base(float coordinate, int dim, out float fraction)
        {
            var clamped = Math.Clamp(coordinate, 0f, dim - 1);
            var index = Math.Min((int)MathF.Floor(clamped), Math.Max(dim - 2, 0));
            fraction = Math.Clamp(clamped - index, 0f, 1f);
            return index;
        }

        private static void Accumulate(Span<float> sh, float radiance, Vector3 direction)
        {
            if (radiance == 0f)
                return;
            sh[0] += radiance * ProbeVolume.Y0;
            sh[1] += radiance * ProbeVolume.Y1 * direction.X;
            sh[2] += radiance * ProbeVolume.Y1 * direction.Y;
            sh[3] += radiance * ProbeVolume.Y1 * direction.Z;
        }
    }

    /// <summary>Unit directions on a Fibonacci sphere (equal-area, deterministic).</summary>
    public static Vector3[] FibonacciSphere(int count)
    {
        var directions = new Vector3[count];
        var golden = MathF.PI * (3f - MathF.Sqrt(5f));
        for (var k = 0; k < count; k++)
        {
            var z = 1f - (2f * k + 1f) / count;
            var radius = MathF.Sqrt(MathF.Max(1f - z * z, 0f));
            var phi = golden * k;
            directions[k] = new Vector3(radius * MathF.Cos(phi), radius * MathF.Sin(phi), z);
        }
        return directions;
    }

    /// <summary>Fixed rotation of probe <paramref name="index"/> (uniform random rotation from an index hash, Shoemake 1992).</summary>
    public static Quaternion ProbeRotation(int index) => RotationOf((uint)index);

    /// <summary>Fixed rotation of a probe of a graded grid by its place in the world, whatever grid it belongs to.</summary>
    internal static Quaternion ProbeRotation(Vector3 position, float spacing)
    {
        const ulong mask = (1UL << 21) - 1;
        var cell = position / spacing;
        return RotationOf((ulong)(long)MathF.Round(cell.X) & mask | ((ulong)(long)MathF.Round(cell.Y) & mask) << 21 | ((ulong)(long)MathF.Round(cell.Z) & mask) << 42);
    }

    private static Quaternion RotationOf(ulong key)
    {
        var state = key * 0x9E3779B97F4A7C15UL + 0x632BE59BD9B4E019UL;
        var u1 = NextUnit(ref state);
        var u2 = NextUnit(ref state);
        var u3 = NextUnit(ref state);
        var a = MathF.Sqrt(1f - u1);
        var b = MathF.Sqrt(u1);
        return new Quaternion(a * MathF.Sin(2f * MathF.PI * u2), a * MathF.Cos(2f * MathF.PI * u2), b * MathF.Sin(2f * MathF.PI * u3), b * MathF.Cos(2f * MathF.PI * u3));
    }

    /// <summary>SplitMix64 step mapped to [0, 1).</summary>
    private static float NextUnit(ref ulong state)
    {
        state += 0x9E3779B97F4A7C15UL;
        var z = state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return (z >> 40) / 16777216f;
    }

    /// <summary>Same window as range_window in scene_common.wgsl.</summary>
    public static float RangeWindow(float distance, float range)
    {
        if (range <= 0f)
            return 1f;
        var r = distance / range;
        var w = Math.Clamp(1f - r * r * r * r, 0f, 1f);
        return w * w;
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static byte ToByte(float value) => (byte)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f);
}
