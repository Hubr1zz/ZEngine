using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// CPU reference of mesh_cull.wgsl: the bounding spheres of the slots, the unnormalized view planes, the per-view marks
/// (live, casting, level of detail, sphere against six planes, the first-phase pyramid test with retest bits, the second-phase test),
/// the prefix sums, the indirect arguments and the visible lists in the same deterministic order. Tests compare the GPU
/// result against it; slots whose test values sit within <see cref="Epsilon"/> of a threshold are reported as
/// ambiguous per view, because GPU and CPU float math (FMA, log2) may round them to opposite sides.
/// </summary>
public static class MeshCullMath
{
    public const uint Live = 1;
    public const uint Casts = 2;

    /// <summary>Visible-list budget (bytes) over all views: capacity x (views + 2) x 4 stays below it.</summary>
    public const ulong VisibleBudget = 64UL << 20;

    /// <summary>Relative tolerance of the ambiguity report.</summary>
    public const float Epsilon = 1e-3f;

    /// <summary>The planes of a view that keeps every sphere (shadow views past the budget share it).</summary>
    public static readonly Vector4 KeepAll = new(0f, 0f, 0f, 1f);

    /// <summary>Shadow views that get a cull of their own at <paramref name="capacity"/> slots: (budget / (capacity x 4)) - 2, at least 1.</summary>
    public static int ShadowViewBudget(uint capacity) => (int)Math.Max(VisibleBudget / ((ulong)Math.Max(capacity, 1u) * 4UL), 3UL) - 2;

    /// <summary>
    /// The six clip planes of a (row-vector, depth 0..1) view-projection, not normalized: x and y within ±w, z within
    /// 0..w. A point p is inside a plane when dot(xyz, p) + w ≥ 0.
    /// </summary>
    public static void Planes(in Matrix4x4 m, Span<Vector4> planes)
    {
        var x = new Vector4(m.M11, m.M21, m.M31, m.M41);
        var y = new Vector4(m.M12, m.M22, m.M32, m.M42);
        var z = new Vector4(m.M13, m.M23, m.M33, m.M43);
        var w = new Vector4(m.M14, m.M24, m.M34, m.M44);
        planes[0] = w + x;
        planes[1] = w - x;
        planes[2] = w + y;
        planes[3] = w - y;
        planes[4] = z;
        planes[5] = w - z;
    }

    /// <summary>World bounding sphere (xyz centre, w radius) of a mesh box under <paramref name="world"/>: the transformed box centre, the half diagonal times the longest column of the linear part.</summary>
    public static Vector4 Sphere(Vector3 boundsMin, Vector3 boundsMax, in Matrix4x4 world)
    {
        var center = Vector3.Transform((boundsMin + boundsMax) * 0.5f, world);
        var scale = MathF.Max(MathF.Max(new Vector3(world.M11, world.M12, world.M13).Length(), new Vector3(world.M21, world.M22, world.M23).Length()), new Vector3(world.M31, world.M32, world.M33).Length());
        return new Vector4(center, (boundsMax - boundsMin).Length() * 0.5f * scale);
    }

    /// <summary>True when the sphere lies beyond one of the six planes (outside() of mesh_cull.wgsl); <paramref name="margin"/> = closeness to a plane.</summary>
    public static bool Outside(ReadOnlySpan<Vector4> planes, Vector4 sphere, out float margin)
    {
        margin = float.MaxValue;
        var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
        for (var p = 0; p < 6; p++)
        {
            var normal = new Vector3(planes[p].X, planes[p].Y, planes[p].Z);
            var length = normal.Length();
            var s = Vector3.Dot(normal, center) + planes[p].W + sphere.W * length;
            if (length > 0f)
                margin = MathF.Min(margin, MathF.Abs(s) / length / (sphere.W + 1f));
            if (Vector3.Dot(normal, center) + planes[p].W < -sphere.W * length)
                return true;
        }
        return false;
    }

    /// <summary>What the cull reads besides the slots: uniforms, planes (6 per view, views 0..<paramref name="ViewCount"/> - 1), runs and the pyramid of each phase.</summary>
    public sealed record Input(Vector4[] Bounds, uint[] Flags, Vector4[] Planes, int ViewCount, GpuMeshRun[] Runs, MeshCullUniforms Cull, MeshLodUniforms Lod, HizLevels? PrevHiz, HizLevels? Hiz, int ArgsLength);

    /// <summary>Result of <see cref="Run"/>: per view (index = view, late view included) the visible slots in placement order, the arguments as the GPU lays them out, and the ambiguous slots per view.</summary>
    public sealed record Result(List<uint>[] Visible, uint[] Args, bool[] ArgsWritten, uint[] Retest, HashSet<uint>[] Ambiguous);

    public static Result Run(Input input)
    {
        var cull = input.Cull;
        var words = (int)cull.Words;
        var views = (int)cull.LateView + 1;
        var bits = new uint[views * words];
        var retest = new uint[words];
        var ambiguous = new HashSet<uint>[views];
        for (var v = 0; v < views; v++)
            ambiguous[v] = [];
        for (var view = 0; view < input.ViewCount; view++)
        {
            var planes = input.Planes.AsSpan(view * 6, 6);
            for (var word = 0; word < words; word++)
            {
                var found = 0u;
                var again = 0u;
                for (var b = 0; b < 32; b++)
                {
                    var slot = (uint)(word * 32 + b);
                    var f = input.Flags[slot];
                    if ((f & Live) == 0 || (view != 0 && (f & Casts) == 0))
                        continue;
                    var sphere = input.Bounds[slot];
                    var selected = MeshLodMath.Selected(input.Lod, view, f, sphere, out var lodMargin);
                    if (lodMargin < Epsilon)
                        ambiguous[view].Add(slot);
                    if (!selected)
                        continue;
                    if (cull.Enabled == 0)
                    {
                        found |= 1u << b;
                        continue;
                    }
                    var outside = Outside(planes, sphere, out var margin);
                    if (margin < Epsilon)
                        ambiguous[view].Add(slot);
                    if (outside)
                        continue;
                    if (view == 0 && cull.HizValid != 0 && input.PrevHiz != null)
                    {
                        var hizMargin = float.MaxValue;
                        var occluded = InstanceCullMath.HizOccluded(new Vector3(sphere.X, sphere.Y, sphere.Z), sphere.W, cull.PrevViewProj, cull.HizSize, cull.HizLevels, input.PrevHiz, ref hizMargin);
                        if (hizMargin < Epsilon)
                            ambiguous[0].Add(slot);
                        if (occluded)
                        {
                            again |= 1u << b;
                            continue;
                        }
                    }
                    found |= 1u << b;
                }
                bits[view * words + word] = found;
                if (view == 0)
                    retest[word] = again;
            }
        }
        var late = (int)cull.LateView;
        for (var word = 0; word < words && input.Hiz != null; word++)
        {
            var found = 0u;
            for (var b = 0; b < 32; b++)
            {
                if ((retest[word] & (1u << b)) == 0)
                    continue;
                var slot = (uint)(word * 32 + b);
                var sphere = input.Bounds[slot];
                var hizMargin = float.MaxValue;
                if (!InstanceCullMath.HizOccluded(new Vector3(sphere.X, sphere.Y, sphere.Z), sphere.W, cull.ViewProj, cull.HizSize, cull.HizLevels, input.Hiz, ref hizMargin))
                    found |= 1u << b;
                if (hizMargin < Epsilon)
                    ambiguous[late].Add(slot);
            }
            bits[late * words + word] = found;
        }
        // A slot ambiguous in the first phase may land in either phase.
        ambiguous[late].UnionWith(ambiguous[0]);

        var visible = new List<uint>[views];
        var args = new uint[input.ArgsLength];
        var written = new bool[input.ArgsLength];
        for (var view = 0; view < views; view++)
        {
            visible[view] = [];
            if (view >= input.ViewCount && view != late)
                continue;
            var offsets = new uint[words + 1];
            for (var word = 0; word < words; word++)
            {
                offsets[word + 1] = offsets[word] + (uint)BitOperations.PopCount(bits[view * words + word]);
                for (var b = 0; b < 32; b++)
                {
                    if ((bits[view * words + word] & (1u << b)) != 0)
                        visible[view].Add((uint)(word * 32 + b));
                }
            }
            foreach (var run in input.Runs)
            {
                var draw = Draw(run, view, cull);
                if (draw == GpuMeshRun.None)
                    continue;
                var first = Prefix(bits, offsets, view, words, run.FirstSlot);
                var count = Prefix(bits, offsets, view, words, run.FirstSlot + run.Count) - first;
                var at = (int)draw * 5;
                args[at] = run.IndexCount;
                args[at + 1] = count;
                args[at + 2] = run.FirstIndex;
                args[at + 3] = run.BaseVertex;
                args[at + 4] = (uint)view * cull.Capacity + first;
                for (var k = 0; k < 5; k++)
                    written[at + k] = true;
            }
        }
        return new Result(visible, args, written, retest, ambiguous);
    }

    /// <summary>The draw a run writes for a view (main, second phase or shadow layout of mesh_cull.wgsl), or <see cref="GpuMeshRun.None"/>.</summary>
    public static uint Draw(in GpuMeshRun run, int view, in MeshCullUniforms cull)
    {
        if (run.ArgsMain == GpuMeshRun.None)
            return GpuMeshRun.None;
        if (view == 0)
            return run.ArgsMain;
        if (view == (int)cull.LateView)
            return cull.LateArgsBase + run.ArgsMain;
        if (run.ArgsShadow == GpuMeshRun.None)
            return GpuMeshRun.None;
        return cull.ShadowArgsBase + (uint)(view - 1) * cull.ShadowRuns + run.ArgsShadow;
    }

    private static uint Prefix(uint[] bits, uint[] offsets, int view, int words, uint slot)
    {
        var word = (int)(slot / 32);
        if (word >= words)
            return offsets[words];
        var mask = (1u << (int)(slot % 32)) - 1u;
        return offsets[word] + (uint)BitOperations.PopCount(bits[view * words + word] & mask);
    }
}
