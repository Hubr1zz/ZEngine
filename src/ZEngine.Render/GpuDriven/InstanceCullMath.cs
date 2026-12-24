using System.Numerics;

namespace ZEngine.Render;

/// <summary>A CPU copy of the depth pyramid: level 0 is ceil(w / 2) x ceil(h / 2), each texel the max depth it covers.</summary>
public sealed class HizLevels(int[] widths, int[] heights, float[][] depths)
{
    public int Count => widths.Length;

    public int Width(int level) => widths[level];

    public int Height(int level) => heights[level];

    public float Load(int level, int x, int y) => depths[level][y * widths[level] + x];

    /// <summary>Builds the pyramid from a full-resolution depth image exactly like hiz.wgsl.</summary>
    public static HizLevels Build(float[] depth, int width, int height)
    {
        var w = new List<int>();
        var h = new List<int>();
        var d = new List<float[]>();
        var srcW = width;
        var srcH = height;
        var src = depth;
        do
        {
            var dw = (srcW + 1) / 2;
            var dh = (srcH + 1) / 2;
            var dst = new float[dw * dh];
            for (var y = 0; y < dh; y++)
            {
                for (var x = 0; x < dw; x++)
                {
                    var x1 = Math.Min(x * 2 + 1, srcW - 1);
                    var y1 = Math.Min(y * 2 + 1, srcH - 1);
                    dst[y * dw + x] = MathF.Max(MathF.Max(src[y * 2 * srcW + x * 2], src[y * 2 * srcW + x1]), MathF.Max(src[y1 * srcW + x * 2], src[y1 * srcW + x1]));
                }
            }
            w.Add(dw);
            h.Add(dh);
            d.Add(dst);
            srcW = dw;
            srcH = dh;
            src = dst;
        }
        while (srcW > 1 || srcH > 1);
        return new HizLevels([.. w], [.. h], [.. d]);
    }

    /// <summary>Number of levels <see cref="Build"/> makes for a <paramref name="width"/> x <paramref name="height"/> depth image.</summary>
    public static int LevelCount(int width, int height)
    {
        var count = 0;
        do
        {
            width = (width + 1) / 2;
            height = (height + 1) / 2;
            count++;
        }
        while (width > 1 || height > 1);
        return count;
    }
}

/// <summary>
/// CPU reference of instance_cull.wgsl (S5): the same per-instance tests (empty slot, cell, distance, frustum,
/// depth-pyramid occlusion, grass thinning) and the same deterministic placement into the per-draw visible lists
/// (workgroup order, then index within the workgroup). Tests compare the GPU result against it; instances whose test
/// values sit within <see cref="Epsilon"/> of a threshold are reported as ambiguous, because GPU and CPU float math
/// (FMA, log2) may round them to opposite sides.
/// </summary>
public static class InstanceCullMath
{
    public const uint FlagMain = 1;
    public const uint FlagAlt = 2;
    public const uint FlagShadow = 4;

    /// <summary>Relative tolerance of the ambiguity report.</summary>
    public const float Epsilon = 1e-3f;

    /// <summary>Grass keep fraction at distance <paramref name="d"/>: 1 before <paramref name="thinStart"/>, 0 at <paramref name="maxDistance"/>.</summary>
    public static float GrassKeep(float d, float thinStart, float maxDistance) => Math.Clamp((maxDistance - d) / MathF.Max(maxDistance - thinStart, 1e-3f), 0f, 1f);

    /// <summary>Stable per-instance value in [0, 1) from <see cref="GpuDrawInstance.Seed"/>.</summary>
    public static float SeedUnit(uint seed) => (seed & 0xFFFFFF) / 16777216f;

    /// <summary>Result of <see cref="Run"/>: per draw the visible instance indices in placement order, and ambiguous instances.</summary>
    public sealed record Result(List<uint>[] Visible, HashSet<uint> Ambiguous);

    public static Result Run(InstanceLayout layout, GpuDrawInstance[] instances, GpuCullCell[] cells, GpuCullSegment[] segments, in CullUniforms cull, HizLevels? hiz)
    {
        var visible = new List<uint>[layout.Draws.Length];
        for (var d = 0; d < visible.Length; d++)
            visible[d] = [];
        var ambiguous = new HashSet<uint>();
        for (var g = 0; g < layout.GroupCount; g++)
        {
            var cell = cells[layout.Groups[g * 2]];
            var segment = segments[layout.Groups[g * 2 + 1]];
            var cellResult = CellVisible(cell, segment, cull, out var cellMargin);
            for (var li = 0; li < InstanceLayout.GroupSize; li++)
            {
                var i = (uint)(g * InstanceLayout.GroupSize + li);
                var flags = 0u;
                var margin = float.MaxValue;
                if (cellResult)
                    flags = InstanceFlags(instances[i], segment, cull, hiz, out margin);
                if (cellMargin < Epsilon && !instances[i].IsEmpty)
                    ambiguous.Add(i);
                if (margin < Epsilon)
                    ambiguous.Add(i);
                for (var output = 0; output < InstanceLayout.Outputs; output++)
                {
                    if ((flags & (1u << output)) != 0)
                        visible[segment.Draw(output)].Add(i);
                }
            }
        }
        return new Result(visible, ambiguous);
    }

    /// <summary>Cell test of a workgroup: non-empty, inside the frustum (AABB) and within the segment's farthest output distance.</summary>
    public static bool CellVisible(in GpuCullCell cell, in GpuCullSegment segment, in CullUniforms cull, out float margin)
    {
        margin = float.MaxValue;
        if (cell.Count == 0)
            return false;
        var min = cell.Min - new Vector3(cull.SwayMargin);
        var max = cell.Max + new Vector3(cull.SwayMargin);
        var reach = segment.MaxDistance;
        if (segment.DrawShadow != InstanceLayout.NoDraw)
            reach = MathF.Max(reach, cull.ShadowDistance);
        var nearest = Vector3.Clamp(cull.Camera, min, max);
        var distance = Vector3.Distance(nearest, cull.Camera);
        margin = Relative(reach - distance, reach);
        if (distance >= reach)
            return false;
        // The shadow output ignores the frustum, so a segment with shadows keeps its off-screen cells.
        if (segment.DrawShadow != InstanceLayout.NoDraw)
            return true;
        for (var p = 0; p < 6; p++)
        {
            var plane = cull.Plane(p);
            var normal = new Vector3(plane.X, plane.Y, plane.Z);
            var positive = new Vector3(normal.X >= 0f ? max.X : min.X, normal.Y >= 0f ? max.Y : min.Y, normal.Z >= 0f ? max.Z : min.Z);
            var s = Vector3.Dot(normal, positive) + plane.W;
            margin = MathF.Min(margin, Relative(s, (max - min).Length() + 1f));
            if (s < 0f)
                return false;
        }
        return true;
    }

    /// <summary>Output bits (<see cref="FlagMain"/>, <see cref="FlagAlt"/>, <see cref="FlagShadow"/>) of one instance; <paramref name="margin"/> = closeness to a threshold.</summary>
    public static uint InstanceFlags(in GpuDrawInstance instance, in GpuCullSegment segment, in CullUniforms cull, HizLevels? hiz, out float margin)
    {
        margin = float.MaxValue;
        if (instance.IsEmpty)
            return 0;
        var sphere = InstanceTemplates.Sphere(instance);
        var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
        var radius = sphere.W + cull.SwayMargin;
        var d = Vector3.Distance(center, cull.Camera);
        var flags = 0u;
        if (segment.DrawShadow != InstanceLayout.NoDraw)
        {
            margin = MathF.Min(margin, Relative(cull.ShadowDistance - (d - radius), cull.ShadowDistance));
            if (d - radius < cull.ShadowDistance)
                flags |= FlagShadow;
        }
        margin = MathF.Min(margin, Relative(segment.MaxDistance - (d - radius), MathF.Min(segment.MaxDistance, 1e6f)));
        if (d - radius >= segment.MaxDistance)
            return flags;
        for (var p = 0; p < 6; p++)
        {
            var plane = cull.Plane(p);
            var s = Vector3.Dot(new Vector3(plane.X, plane.Y, plane.Z), center) + plane.W + radius;
            margin = MathF.Min(margin, Relative(s, radius + 1f));
            if (s < 0f)
                return flags;
        }
        if (cull.HizValid != 0 && hiz != null && HizOccluded(center, radius, cull, hiz, ref margin))
            return flags;
        if (instance.Kind == InstanceKind.Blade)
        {
            var keep = GrassKeep(Vector3.Distance(instance.Position, cull.Camera), cull.ThinStart, segment.MaxDistance);
            var h = SeedUnit(instance.Seed);
            margin = MathF.Min(margin, MathF.Abs(keep - h) * 0.1f);
            margin = MathF.Min(margin, MathF.Abs(keep - h - cull.FadeWidth) * 0.1f);
            if (h >= keep)
                return flags;
            if (keep - h < cull.FadeWidth)
                return flags | FlagAlt;
        }
        return flags | FlagMain;
    }

    /// <summary>True when the sphere's nearest depth in the previous frame lies behind the pyramid's max depth over its footprint.</summary>
    public static bool HizOccluded(Vector3 center, float radius, in CullUniforms cull, HizLevels hiz, ref float margin) => HizOccluded(center, radius, cull.PrevViewProj, cull.HizSize, cull.HizLevels, hiz, ref margin);

    /// <summary>
    /// hiz_occluded of hiz_common.wgsl: true when the sphere's nearest depth under <paramref name="viewProj"/> lies behind
    /// the pyramid's max depth over its footprint (<paramref name="hizSize"/> = full-resolution depth size).
    /// </summary>
    public static bool HizOccluded(Vector3 center, float radius, in Matrix4x4 viewProj, Vector2 hizSize, uint hizLevels, HizLevels hiz, ref float margin)
    {
        var lo = new Vector3(float.MaxValue);
        var hi = new Vector3(float.MinValue);
        for (var k = 0; k < 8; k++)
        {
            var corner = center + new Vector3((k & 1) != 0 ? radius : -radius, (k & 2) != 0 ? radius : -radius, (k & 4) != 0 ? radius : -radius);
            var clip = Vector4.Transform(new Vector4(corner, 1f), viewProj);
            margin = MathF.Min(margin, Relative(clip.W - 1e-4f, MathF.Abs(clip.W) + 1f));
            if (clip.W <= 1e-4f)
                return false;
            var ndc = new Vector3(clip.X, clip.Y, clip.Z) / clip.W;
            lo = Vector3.Min(lo, ndc);
            hi = Vector3.Max(hi, ndc);
        }
        margin = MathF.Min(margin, MathF.Abs(lo.Z));
        if (lo.Z < 0f)
            return false;
        var w = hizSize.X;
        var h = hizSize.Y;
        var px0 = (lo.X * 0.5f + 0.5f) * w;
        var px1 = (hi.X * 0.5f + 0.5f) * w;
        var py0 = (0.5f - hi.Y * 0.5f) * h;
        var py1 = (0.5f - lo.Y * 0.5f) * h;
        if (px1 < 0f || py1 < 0f || px0 > w || py0 > h)
            return false;
        px0 = Math.Clamp(px0, 0f, w - 1f);
        px1 = Math.Clamp(px1, 0f, w - 1f);
        py0 = Math.Clamp(py0, 0f, h - 1f);
        py1 = Math.Clamp(py1, 0f, h - 1f);
        var size = MathF.Max(px1 - px0, py1 - py0);
        var log = MathF.Log2(MathF.Max(size, 1f));
        margin = MathF.Min(margin, MathF.Abs(log - MathF.Round(log)) * 0.1f + (log < 0.01f ? 1f : 0f));
        var level = (int)MathF.Max(MathF.Ceiling(log) - 1f, 0f);
        level = Math.Min(level, (int)hizLevels - 1);
        var scale = 1f / (2 << level);
        var dimX = hiz.Width(level);
        var dimY = hiz.Height(level);
        // Texel boundaries: a footprint edge on a texel edge may round either way.
        margin = MathF.Min(margin, MathF.Min(MathF.Min(EdgeMargin(px0 * scale), EdgeMargin(px1 * scale)), MathF.Min(EdgeMargin(py0 * scale), EdgeMargin(py1 * scale))));
        var x0 = Math.Min((int)(px0 * scale), dimX - 1);
        var x1 = Math.Min((int)(px1 * scale), dimX - 1);
        var y0 = Math.Min((int)(py0 * scale), dimY - 1);
        var y1 = Math.Min((int)(py1 * scale), dimY - 1);
        var z = MathF.Max(MathF.Max(hiz.Load(level, x0, y0), hiz.Load(level, x1, y0)), MathF.Max(hiz.Load(level, x0, y1), hiz.Load(level, x1, y1)));
        margin = MathF.Min(margin, MathF.Abs(lo.Z - z) * 100f);
        return lo.Z > z;
    }

    /// <summary>Distance of a texel coordinate to the nearest texel edge; exact integers (clamped screen edges) are not ambiguous.</summary>
    private static float EdgeMargin(float texel)
    {
        var distance = MathF.Abs(texel - MathF.Round(texel));
        if (distance == 0f)
            return float.MaxValue;
        return distance * 10f;
    }

    private static float Relative(float value, float scale) => MathF.Abs(value) / MathF.Max(MathF.Abs(scale), 1e-6f);
}
