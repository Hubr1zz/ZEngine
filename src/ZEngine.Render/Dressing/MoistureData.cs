using System.Diagnostics;
using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>
/// The baked moisture field of a scene (<see cref="MoistureField.Bake"/>; R8 texels, x fastest then y then z, at texel
/// centers): derived data, rebuilt from the moisture.* keys and the moisture sources at every load and never stored.
/// One copy serves everything that asks "how damp is it here": the material mask (geometry pass), the surface wetness and
/// the rain drying speed (lighting pass) sample it as a 3D texture; foliage and decal density (<see cref="ApplyGates"/>)
/// sample the same texels on the CPU with <see cref="Sample"/>.
/// </summary>
public sealed record MoistureData(byte[] Texels, int Width, int Height, int Depth, Vector3 BoundsMin, Vector3 BoundsMax)
{
    /// <summary>Note for the log when a dressing has gates and there is no field.</summary>
    public const string UnusedGates = "moisture: the dressing has moisture gates but the params have no moisture.* keys; nothing is thinned";

    /// <summary>
    /// Bakes the field of the moisture.* keys of <paramref name="file"/> into <see cref="Scene.Moisture"/> and thins the
    /// scene dressing by its moisture gates; false when the file has no moisture.base (gated dressing then stays whole).
    /// </summary>
    public static bool ApplyIfPresent(Scene scene, ParamFile file, TextWriter log)
    {
        var field = MoistureField.Read(file, scene.Source);
        if (field == null)
        {
            if (scene.FoliageGates.Count > 0 || scene.Decals.Any(decal => decal.Gate != default))
                log.WriteLine(UnusedGates);
            return false;
        }
        var start = Stopwatch.GetTimestamp();
        var (nx, ny, nz) = field.Resolution;
        scene.Moisture = new MoistureData(field.Bake(), nx, ny, nz, field.BoundsMin, field.BoundsMax);
        var bakeMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var gates = scene.Moisture.ApplyGates(scene);
        log.WriteLine($"moisture: {nx}x{ny}x{nz} from {field.Sources.Count} sources in {bakeMs:F0} ms; gates removed {gates.Foliage} foliage entries and {gates.Decals} decals, faded {gates.Faded} decals");
        return true;
    }

    /// <summary>
    /// The field at <paramref name="p"/> 0..1: trilinear between texel centers, clamped at the bounds, the same value a
    /// linear clamp-to-edge sampler returns on the GPU.
    /// </summary>
    public float Sample(Vector3 p)
    {
        var uvw = (p - BoundsMin) / (BoundsMax - BoundsMin);
        var x = Math.Clamp(uvw.X * Width - 0.5f, 0f, Width - 1);
        var y = Math.Clamp(uvw.Y * Height - 0.5f, 0f, Height - 1);
        var z = Math.Clamp(uvw.Z * Depth - 0.5f, 0f, Depth - 1);
        var x0 = (int)x;
        var y0 = (int)y;
        var z0 = (int)z;
        var x1 = Math.Min(x0 + 1, Width - 1);
        var y1 = Math.Min(y0 + 1, Height - 1);
        var z1 = Math.Min(z0 + 1, Depth - 1);
        var fx = x - x0;
        var fy = y - y0;
        var fz = z - z0;
        var near = Lerp(Lerp(Texel(x0, y0, z0), Texel(x1, y0, z0), fx), Lerp(Texel(x0, y1, z0), Texel(x1, y1, z0), fx), fy);
        var far = Lerp(Lerp(Texel(x0, y0, z1), Texel(x1, y0, z1), fx), Lerp(Texel(x0, y1, z1), Texel(x1, y1, z1), fx), fy);
        return Lerp(near, far, fz) / 255f;
    }

    /// <summary>
    /// Share kept at field value <paramref name="moisture"/> by a gate lo..hi: 0 at lo, 1 at hi, linear between (lo above
    /// hi = a gate for dry places).
    /// </summary>
    public static float GateFactor(Vector2 gate, float moisture) => Math.Clamp((moisture - gate.X) / (gate.Y - gate.X), 0f, 1f);

    /// <summary>
    /// Density by moisture (dressing keys moisture.foliage.* / moisture.decal.*): a gated foliage entry stays when its
    /// fixed pick (hash of its key) is below the gate factor at its anchor, a gated decal's weights are scaled by the factor
    /// at its center (removed at 0). Runs once per load; the gates are consumed. Returns the removed foliage entries, the
    /// removed decals and the decals kept with lower weights.
    /// </summary>
    public (int Foliage, int Decals, int Faded) ApplyGates(Scene scene) => ApplyGates(scene.DrawInstances, scene.FoliageGates, scene.Decals, Sample);

    /// <summary>The same for lists of their own and any field <paramref name="moisture"/>, from any thread.</summary>
    public static (int Foliage, int Decals, int Faded) ApplyGates(List<GpuDrawInstance> cards, List<FoliageGate> gates, List<Decal> decals, Func<Vector3, float> moisture)
    {
        var removedFoliage = 0;
        if (gates.Count > 0)
        {
            var kept = new List<GpuDrawInstance>(cards.Count);
            var next = 0;
            foreach (var gate in gates)
            {
                for (; next < gate.First; next++)
                    kept.Add(cards[next]);
                if (gate.Pick < GateFactor(gate.Range, moisture(gate.Position)))
                {
                    for (var i = 0; i < gate.Count; i++)
                        kept.Add(cards[gate.First + i]);
                }
                else
                {
                    removedFoliage++;
                }
                next = gate.First + gate.Count;
            }
            for (; next < cards.Count; next++)
                kept.Add(cards[next]);
            cards.Clear();
            cards.AddRange(kept);
            gates.Clear();
        }
        var removedDecals = 0;
        var faded = 0;
        for (var i = decals.Count - 1; i >= 0; i--)
        {
            var decal = decals[i];
            if (decal.Gate == default)
                continue;
            var factor = GateFactor(decal.Gate, moisture(decal.World.Translation));
            if (factor <= 0f)
            {
                decals.RemoveAt(i);
                removedDecals++;
                continue;
            }
            if (factor < 1f)
                faded++;
            decals[i] = decal with { Weights = decal.Weights * factor, CoreWeights = decal.CoreWeights * factor, Gate = default };
        }
        return (removedFoliage, removedDecals, faded);
    }

    private float Texel(int x, int y, int z) => Texels[(z * Height + y) * Width + x];

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}

/// <summary>
/// One gated foliage entry of the dressing: its draw instances <see cref="First"/>..First + Count − 1, its anchor, the gate
/// lo..hi and its fixed pick 0..1 (<see cref="MoistureData.ApplyGates"/>).
/// </summary>
public readonly record struct FoliageGate(int First, int Count, Vector3 Position, Vector2 Range, float Pick);
