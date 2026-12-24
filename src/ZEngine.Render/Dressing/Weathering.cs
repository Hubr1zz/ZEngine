using System.Globalization;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Render;

public enum MoistureKind
{
    Plane,
    Point,
    Segment,
}

/// <summary>One moisture source (<see cref="MoistureSourceComponent"/>): weight g = exp(-(distance / radius)^2); delta &gt; 0 adds, delta &lt; 0 dries.</summary>
public readonly record struct MoistureSource(string Name, MoistureKind Kind, Vector3 A, Vector3 B, Vector3 Normal, float Radius, float Delta);

/// <summary>
/// The moisture.* keys of a streamed world (docs/雨淋潮湿.md 12.3): moisture.base and moisture.height for regions without a
/// <see cref="RegionMoistureComponent"/>, and <c>moisture.cell = 0.5</c>, the cell of the window (m, 0.25 to 2: a smaller window would be all fade, see moisture.wgsl).
/// </summary>
public sealed record MoistureSettings(float Base, Vector4 Height, float Cell)
{
    /// <summary>Null when the file has no moisture.base.</summary>
    public static MoistureSettings? Read(ParamFile file)
    {
        if (!file.TryGetString("moisture.base", out _))
            return null;
        var (start, height) = MoistureField.ReadBase(file);
        return new MoistureSettings(start, height, Math.Clamp(file.GetFloat("moisture.cell", 0.5f), 0.25f, 2f));
    }
}

/// <summary>
/// Shared moisture field (预研规划 第 5 节"场景旧化与装扮的核心能力" P0): the <see cref="MoistureSourceComponent"/> entities of
/// the scene and the moisture.* keys of its .params. Baked once per load into <see cref="MoistureData"/>, which the
/// material mask (layer 2, <see cref="Weathering"/>), the surface wetness with the rain drying speed (rain.wgsl) and the
/// density gates of the dressing all read. Keys, engine coordinates (Y up):
/// <code>
/// moisture.base = 0                                   value before the sources
/// moisture.height = y0 y1 factor0 factor1             linear height ramp applied last
/// moisture.bounds = minx miny minz maxx maxy maxz     extent of the baked 3D texture
/// moisture.resolution = nx ny nz                      texels of the baked R8 texture (derived data, rebuilt from text)
/// </code>
/// Result = clamp((base + sum of wet delta x g) x product of (1 + dry delta x g) x height ramp, 0, 1).
/// </summary>
public sealed class MoistureField
{
    public float Base { get; private init; }

    /// <summary>y0, y1, factor at y0, factor at y1.</summary>
    public Vector4 Height { get; private init; }

    public Vector3 BoundsMin { get; private init; }

    public Vector3 BoundsMax { get; private init; }

    public (int X, int Y, int Z) Resolution { get; private init; }

    public IReadOnlyList<MoistureSource> Sources { get; private init; } = [];

    /// <summary>The field from the moisture.* keys and the sources of <paramref name="scene"/> (none when null), or null when the file has no moisture.base.</summary>
    public static MoistureField? Read(ParamFile file, ComposedScene? scene)
    {
        if (!file.TryGetString("moisture.base", out _))
            return null;
        var (start, height) = ReadBase(file);
        var bounds = Floats(file, "moisture.bounds", 6);
        var resolution = Floats(file, "moisture.resolution", 3);
        var min = new Vector3(bounds[0], bounds[1], bounds[2]);
        var max = new Vector3(bounds[3], bounds[4], bounds[5]);
        if (max.X <= min.X || max.Y <= min.Y || max.Z <= min.Z)
            throw new FormatException("'moisture.bounds': max must exceed min on every axis");
        var res = ((int)resolution[0], (int)resolution[1], (int)resolution[2]);
        if (res.Item1 < 2 || res.Item2 < 2 || res.Item3 < 2 || res.Item1 * res.Item2 * res.Item3 > 4_000_000)
            throw new FormatException("'moisture.resolution': each axis 2 or more, at most 4M texels");
        return new MoistureField
        {
            Base = start,
            Height = height,
            BoundsMin = min,
            BoundsMax = max,
            Resolution = res,
            Sources = [.. (scene?.Each<MoistureSourceComponent>() ?? []).Select(item => ReadSource(item.Entity, item.Component))],
        };
    }

    /// <summary>moisture.base and moisture.height.</summary>
    internal static (float Base, Vector4 Height) ReadBase(ParamFile file)
    {
        var height = Floats(file, "moisture.height", 4);
        if (height[1] <= height[0])
            throw new FormatException("'moisture.height': y1 must exceed y0");
        return (Floats(file, "moisture.base", 1)[0], new Vector4(height[0], height[1], height[2], height[3]));
    }

    public float Evaluate(Vector3 p)
    {
        var wet = Base;
        var dry = 1f;
        foreach (var source in Sources)
        {
            var distance = Distance(source, p);
            var g = MathF.Exp(-(distance / source.Radius) * (distance / source.Radius));
            if (source.Delta > 0f)
                wet += source.Delta * g;
            else
                dry *= 1f + source.Delta * g;
        }
        return Math.Clamp(wet * dry * Ramp(Height, p.Y), 0f, 1f);
    }

    /// <summary>Distance (m) from a source.</summary>
    internal static float Distance(in MoistureSource source, Vector3 p) => source.Kind switch
    {
        MoistureKind.Plane => MathF.Abs(Vector3.Dot(p - source.A, source.Normal)),
        MoistureKind.Point => Vector3.Distance(p, source.A),
        _ => SegmentDistance(p, source.A, source.B),
    };

    /// <summary>Factor of a height ramp (y0, y1, factor at y0, factor at y1).</summary>
    internal static float Ramp(Vector4 height, float y)
    {
        var t = Math.Clamp((y - height.X) / (height.Y - height.X), 0f, 1f);
        return height.Z + (height.W - height.Z) * t;
    }

    /// <summary>R8 texels, x fastest then y then z, sampled at texel centers.</summary>
    public byte[] Bake()
    {
        var (nx, ny, nz) = Resolution;
        var texels = new byte[nx * ny * nz];
        WorkerPool.Shared.Run(new BakeJob(this, texels), nz, 1);
        return texels;
    }

    /// <summary>Bakes z slices [start, end); each texel is written only by its own slice.</summary>
    private readonly struct BakeJob(MoistureField field, byte[] texels) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            var (nx, ny, nz) = field.Resolution;
            var size = field.BoundsMax - field.BoundsMin;
            for (var z = start; z < end; z++)
            {
                for (var y = 0; y < ny; y++)
                {
                    for (var x = 0; x < nx; x++)
                    {
                        var p = field.BoundsMin + size * new Vector3((x + 0.5f) / nx, (y + 0.5f) / ny, (z + 0.5f) / nz);
                        texels[(z * ny + y) * nx + x] = (byte)MathF.Round(field.Evaluate(p) * 255f);
                    }
                }
            }
        }
    }

    internal static MoistureSource ReadSource(ComposedEntity entity, MoistureSourceComponent source)
    {
        var normal = source.Shape == MoistureKind.Plane ? ParticleScene.WorldNormal(entity, source.Normal) : default;
        var end = source.Shape == MoistureKind.Segment ? Vector3.Transform(source.End, entity.World) : default;
        return new MoistureSource(entity.Name, source.Shape, entity.Position, end, normal, source.Radius, source.Delta);
    }

    private static float[] Floats(ParamFile file, string key, int count)
    {
        if (!file.TryGetString(key, out var value))
            throw new FormatException($"missing '{key}'");
        var numbers = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(f => Number(f, key)).ToArray();
        if (numbers.Length != count)
            throw new FormatException($"'{key}': expected {count} numbers, got {numbers.Length}");
        return numbers;
    }

    private static float Number(string text, string key)
    {
        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !float.IsFinite(value))
            throw new FormatException($"'{key}': '{text}' is not a number");
        return value;
    }

    private static float SegmentDistance(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        var t = Math.Clamp(Vector3.Dot(p - a, ab) / MathF.Max(ab.LengthSquared(), 1e-12f), 0f, 1f);
        return Vector3.Distance(p, a + ab * t);
    }
}

/// <summary>
/// Layer 2 material mask (预研规划 第 5 节): secondary-row weights computed per pixel in the geometry pass from the world
/// normal, the baked moisture field and world-space noise, written into gbuffer.material g/b (the strongest of the
/// material's own secondary row, moss, streak, dust and crevice grime). Keys of the scene .params:
/// <code>
/// weathering.rows = &lt;moss&gt; &lt;streak&gt; &lt;dust&gt; &lt;grime&gt;     palette rows (e.g. moss rust dust grime)
/// weathering.moss = up0 up1 threshold breakup scale     moss on up-facing wet surfaces: normal.y ramp up0..up1, moisture
///                                                     threshold, noise breakup of that threshold, noise scale in meters
/// weathering.streak = threshold breakup width length    vertical streaks on walls: noise cell width / length in meters,
///                                                     moisture shifts the threshold by breakup
/// weathering.dust = threshold breakup scale             dust on up-facing dry surfaces
/// weathering.grime = threshold breakup ao_weight scale  grime in crevices: max(vertex _CAVITY, ao_weight x (1 - texture
///                                                     AO)) plus noise breakup, any orientation
/// weathering.material.&lt;material&gt; = moss streak dust grime   per material amount 0..1 (unlisted materials: none)
/// </code>
/// Needs the moisture.* keys (<see cref="MoistureField"/>).
/// </summary>
public static class Weathering
{
    private const string MaterialPrefix = "weathering.material.";

    /// <summary>Applies the weathering.* keys of <paramref name="file"/> to <paramref name="scene"/>; false when absent.</summary>
    public static bool ApplyIfPresent(Scene scene, ParamFile file, Palette palette, TextWriter log)
    {
        if (!file.TryGetString("weathering.rows", out var rowsText))
            return false;
        if (scene.Moisture == null && scene.MoistureWindow == null && !MoistureData.ApplyIfPresent(scene, file, log))
            throw new FormatException("weathering.* needs the moisture.* keys");
        var rows = rowsText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (rows.Length != 4)
            throw new FormatException($"'weathering.rows': expected 4 palette rows (moss streak dust grime), got '{rowsText}'");
        var moss = Numbers(file, "weathering.moss", 5);
        var streak = Numbers(file, "weathering.streak", 4);
        var dust = Numbers(file, "weathering.dust", 3);
        var grime = Numbers(file, "weathering.grime", 4);
        if (moss[4] <= 0f || streak[2] <= 0f || streak[3] <= 0f || dust[2] <= 0f || grime[3] <= 0f)
            throw new FormatException("weathering: noise scale, streak width and length must be positive");
        var applied = 0;
        foreach (var key in file.Keys.Where(k => k.StartsWith(MaterialPrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var name = key[MaterialPrefix.Length..];
            var numbers = Numbers(file, key, 4);
            var amounts = Vector4.Clamp(new Vector4(numbers[0], numbers[1], numbers[2], numbers[3]), Vector4.Zero, Vector4.One);
            var before = applied;
            // The regions of a world each bring their own material of a name.
            for (var i = 0; i < scene.Materials.Count; i++)
            {
                if (scene.Materials[i].Name != name)
                    continue;
                scene.Materials[i] = scene.Materials[i] with { Weather = amounts };
                applied++;
            }
            if (applied == before)
                throw new FormatException($"'{key}': scene has no material '{name}'");
        }
        scene.Weathering = new WeatheringData(new GpuWeathering
        {
            MossRow = Row(palette, rows[0]),
            StreakRow = Row(palette, rows[1]),
            DustRow = Row(palette, rows[2]),
            Enabled = 1,
            Moss = new Vector4(moss[0], moss[1], moss[2], moss[3]),
            Streak = new Vector4(streak[0], streak[1], streak[2], streak[3]),
            Dust = new Vector4(dust[0], dust[1], dust[2], moss[4]),
            Grime = new Vector4(grime[0], grime[1], grime[2], grime[3]),
            GrimeRow = Row(palette, rows[3]),
        });
        log.WriteLine($"weathering: rows {rows[0]}/{rows[1]}/{rows[2]}/{rows[3]}, {applied} materials");
        return true;
    }

    private static uint Row(Palette palette, string name)
    {
        var row = palette.FindRow(name) ?? throw new FormatException($"'weathering.rows': palette '{palette.Name}' has no row '{name}'");
        return (uint)row.Index;
    }

    private static float[] Numbers(ParamFile file, string key, int count)
    {
        if (!file.TryGetString(key, out var value))
            throw new FormatException($"missing '{key}'");
        var fields = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != count)
            throw new FormatException($"'{key}': expected {count} numbers, got {fields.Length}");
        var numbers = new float[count];
        for (var i = 0; i < count; i++)
        {
            if (!float.TryParse(fields[i], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]) || !float.IsFinite(numbers[i]))
                throw new FormatException($"'{key}': '{fields[i]}' is not a number");
        }
        return numbers;
    }
}

/// <summary>The weathering uniform of a scene (the moisture texels it samples are <see cref="Scene.Moisture"/>).</summary>
public sealed record WeatheringData(GpuWeathering Uniform);
