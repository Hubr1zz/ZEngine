using System.Numerics;
using System.Runtime.InteropServices;

namespace ZEngine.Render;

/// <summary>WGSL <c>Cell</c> (32 bytes): cull cell bounds (conservative, before the runtime sway margin) and its instance range.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuCullCell
{
    public Vector3 Min;
    public uint First;
    public Vector3 Max;
    /// <summary>Instances in the cell; 0 = empty (the whole cell is skipped).</summary>
    public uint Count;
}

/// <summary>
/// WGSL <c>Segment</c> (32 bytes): a run of workgroups (256 instances each) of one <see cref="InstanceKind"/> and the
/// draws its instances can go to: main, alt (grass blades in the dither fade band) and shadow (<see cref="InstanceLayout.NoDraw"/> = none).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuCullSegment
{
    public uint FirstGroup;
    public uint GroupCount;
    public uint Kind;
    /// <summary>Draw distance of the main and alt outputs (m, sphere surface to camera).</summary>
    public float MaxDistance;
    public uint DrawMain;
    public uint DrawAlt;
    public uint DrawShadow;
    public uint Pad;

    public readonly uint Draw(int output) => output switch
    {
        0 => DrawMain,
        1 => DrawAlt,
        _ => DrawShadow,
    };
}

/// <summary>WGSL <c>DrawInfo</c> (16 bytes): batch index template and visible-list region of one indirect draw.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuDrawInfo
{
    /// <summary>Indices of one batch (<see cref="InstanceTemplates.BatchSize"/> x <see cref="InstanceTemplates.IndicesPerCard"/>).</summary>
    public uint IndexCount;
    public uint FirstIndex;
    /// <summary>First entry of this draw's region in the visible list.</summary>
    public uint VisibleBase;
    /// <summary>Entries reserved (the segment's padded instance count).</summary>
    public uint Capacity;
}

/// <summary>
/// WGSL <c>DrawSlot</c> (uniform, read through a 256-byte dynamic offset per draw): where the vertex shader finds its
/// instances (visible[visible_base + vertex_index / vertices per instance]) and the template it expands.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuDrawSlot
{
    public const int Stride = 256;

    public uint VisibleBase;
    public uint Kind;
    public uint Segments;
    public uint Pad;
}

/// <summary>
/// WGSL <c>Cull</c> uniform (208 bytes) of instance_cull.wgsl. Planes are normalized (xyz normal pointing inside, w
/// offset) from the jittered view-projection the frame rasterizes with.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CullUniforms
{
    public Vector4 Plane0;
    public Vector4 Plane1;
    public Vector4 Plane2;
    public Vector4 Plane3;
    public Vector4 Plane4;
    public Vector4 Plane5;
    public Vector3 Camera;
    /// <summary>Added to every sphere radius and cell bound: wind sway (m).</summary>
    public float SwayMargin;
    /// <summary>View-projection the depth pyramid was rendered with (previous frame, jittered).</summary>
    public Matrix4x4 PrevViewProj;
    /// <summary>Full-resolution size of the depth the pyramid was built from.</summary>
    public Vector2 HizSize;
    public uint HizLevels;
    /// <summary>1 = occlusion test against the pyramid; 0 = no usable history (first frame, resize, camera cut, off).</summary>
    public uint HizValid;
    /// <summary>Shadow output: instances whose sphere is closer than this to the camera (shadow.max_distance).</summary>
    public float ShadowDistance;
    /// <summary>Grass: distance where thinning starts (keep = 1 before it, 0 at the segment's max distance).</summary>
    public float ThinStart;
    /// <summary>Grass: keep - hash below this goes to the dithered alt draw instead of the main draw.</summary>
    public float FadeWidth;
    public uint SegmentCount;

    public readonly Vector4 Plane(int index) => index switch
    {
        0 => Plane0,
        1 => Plane1,
        2 => Plane2,
        3 => Plane3,
        4 => Plane4,
        _ => Plane5,
    };

    /// <summary>Sets the six frustum planes of a (row-vector, depth 0..1) view-projection, normalized.</summary>
    public void SetFrustum(Matrix4x4 m)
    {
        var c0 = new Vector4(m.M11, m.M21, m.M31, m.M41);
        var c1 = new Vector4(m.M12, m.M22, m.M32, m.M42);
        var c2 = new Vector4(m.M13, m.M23, m.M33, m.M43);
        var c3 = new Vector4(m.M14, m.M24, m.M34, m.M44);
        Plane0 = Normalize(c3 + c0);
        Plane1 = Normalize(c3 - c0);
        Plane2 = Normalize(c3 + c1);
        Plane3 = Normalize(c3 - c1);
        Plane4 = Normalize(c2);
        Plane5 = Normalize(c3 - c2);
    }

    private static Vector4 Normalize(Vector4 plane) => plane / new Vector3(plane.X, plane.Y, plane.Z).Length();
}

/// <summary>
/// CPU-side bucketing of GPU-driven instances into the resident layout the cull walks (S5, docs/S5GPU驱动.md 3):
/// static instances sorted by kind into segments and by grid cell within a segment, each cell padded to whole
/// 256-instance workgroups so a workgroup belongs to exactly one cell and one segment; then the grass ring, one cell per
/// chunk slot. Draws: main and shadow per static segment, main and alt (dither fade) for grass. A streamed world has
/// only room for cards (<see cref="DressingRoom"/>): every workgroup is a cull cell of its own, empty until
/// <see cref="StreamedCards"/> fills it.
/// </summary>
public sealed class InstanceLayout
{
    public const int GroupSize = 256;
    public const uint NoDraw = 0xFFFFFFFF;
    /// <summary>Visible-list entry past a draw's count, up to the end of its last batch: the vertex shader collapses it.</summary>
    public const uint NoInstance = 0xFFFFFFFF;
    /// <summary>Most workgroups of a <see cref="DressingRoom"/>: with 64 bytes per instance they fill 128 MiB, the default limit of a storage binding.</summary>
    public const int MaxGroups = 8192;
    /// <summary>Outputs per instance: main, alt, shadow.</summary>
    public const int Outputs = 3;

    private static readonly InstanceKind[] StaticKinds = [InstanceKind.Flat, InstanceKind.Card, InstanceKind.Hang];

    private InstanceLayout()
    {
    }

    /// <summary>All instance slots (static, padding, grass ring), <see cref="GroupSize"/> per workgroup; empty for a <see cref="DressingRoom"/>, whose slots start as zeros.</summary>
    public GpuDrawInstance[] Instances { get; private set; } = [];

    public GpuCullCell[] Cells { get; private set; } = [];

    /// <summary>Per workgroup: cell index, segment index.</summary>
    public uint[] Groups { get; private set; } = [];

    public GpuCullSegment[] Segments { get; private set; } = [];

    public GpuDrawInfo[] Draws { get; private set; } = [];

    /// <summary>Kind of each draw (index template).</summary>
    public InstanceKind[] DrawKinds { get; private set; } = [];

    /// <summary>"card.main", "card.shadow", "blade.alt"…</summary>
    public string[] DrawNames { get; private set; } = [];

    public int GroupCount => Groups.Length / 2;

    /// <summary>Instance slots of all workgroups.</summary>
    public int InstanceCount => GroupCount * GroupSize;

    /// <summary>Sum of draw capacities (visible list length).</summary>
    public int VisibleCount { get; private set; }

    /// <summary>Non-empty static instances.</summary>
    public int StaticCount { get; private set; }

    /// <summary>First grass instance slot, first grass cell, slot count and instances per slot (0 slots = no grass).</summary>
    public int GrassFirstInstance { get; private set; }

    public int GrassFirstCell { get; private set; }

    public int GrassSlots { get; private set; }

    public int GrassSlotCapacity { get; private set; }

    /// <summary>Index of the grass segment, or -1.</summary>
    public int GrassSegment { get; private set; } = -1;

    public bool IsEmpty => Groups.Length == 0;

    /// <summary>Workgroups that <paramref name="instances"/> instances take.</summary>
    public static int GroupsFor(int instances) => (instances + GroupSize - 1) / GroupSize;

    /// <summary>First workgroup of the segment of <paramref name="kind"/>, or -1 when there is none.</summary>
    public int FirstGroup(InstanceKind kind)
    {
        foreach (var segment in Segments)
        {
            if (segment.Kind == (uint)kind)
                return (int)segment.FirstGroup;
        }
        return -1;
    }

    /// <param name="cellSize">Static cell edge on the xz plane (m).</param>
    /// <param name="grassSlotCapacity">Instances per grass chunk slot (a multiple of <see cref="GroupSize"/>).</param>
    /// <param name="room">Room for the cards of a streamed world, which has neither <paramref name="statics"/> nor grass.</param>
    public static InstanceLayout Build(IReadOnlyList<GpuDrawInstance> statics, float cellSize, int grassSlots = 0, int grassSlotCapacity = 0, DressingRoom? room = null)
    {
        if (room != null && (statics.Count > 0 || grassSlots > 0))
            throw new ArgumentException("a streamed world has no fixed cards and no grass", nameof(room));
        if (grassSlotCapacity % GroupSize != 0)
            throw new ArgumentException($"grass slot capacity {grassSlotCapacity} is not a multiple of {GroupSize}", nameof(grassSlotCapacity));
        var layout = new InstanceLayout();
        var (_, firstIndex) = InstanceTemplates.BuildIndices();
        var instances = new List<GpuDrawInstance>();
        var cells = new List<GpuCullCell>();
        var groups = new List<uint>();
        var segments = new List<GpuCullSegment>();
        var draws = new List<GpuDrawInfo>();
        var drawKinds = new List<InstanceKind>();
        var drawNames = new List<string>();

        uint AddDraw(InstanceKind kind, string output, int capacity)
        {
            draws.Add(new GpuDrawInfo { IndexCount = (uint)(InstanceTemplates.BatchSize * InstanceTemplates.IndicesPerCard(kind)), FirstIndex = (uint)firstIndex[(int)kind], VisibleBase = (uint)layout.VisibleCount, Capacity = (uint)capacity });
            drawKinds.Add(kind);
            drawNames.Add($"{kind.ToString().ToLowerInvariant()}.{output}");
            layout.VisibleCount += capacity;
            return (uint)(draws.Count - 1);
        }

        void AddStaticSegment(InstanceKind kind, int firstGroup)
        {
            var groupCount = groups.Count / 2 - firstGroup;
            var capacity = groupCount * GroupSize;
            var main = AddDraw(kind, "main", capacity);
            var shadow = AddDraw(kind, "shadow", capacity);
            segments.Add(new GpuCullSegment { FirstGroup = (uint)firstGroup, GroupCount = (uint)groupCount, Kind = (uint)kind, MaxDistance = float.MaxValue, DrawMain = main, DrawAlt = NoDraw, DrawShadow = shadow });
        }

        foreach (var kind in StaticKinds)
        {
            if (room == null || room.GroupsOf(kind) == 0)
                continue;
            var firstGroup = cells.Count;
            for (var i = 0; i < room.GroupsOf(kind); i++)
            {
                groups.AddRange([(uint)cells.Count, (uint)segments.Count]);
                cells.Add(new GpuCullCell { First = (uint)(cells.Count * GroupSize), Count = 0 });
            }
            AddStaticSegment(kind, firstGroup);
        }

        foreach (var kind in StaticKinds)
        {
            var ofKind = new List<GpuDrawInstance>();
            foreach (var instance in statics)
            {
                if (instance.Kind == kind && !instance.IsEmpty)
                    ofKind.Add(instance);
            }
            if (ofKind.Count == 0)
                continue;
            layout.StaticCount += ofKind.Count;
            var segmentIndex = (uint)segments.Count;
            var firstGroup = groups.Count / 2;
            var byCell = new SortedDictionary<(int X, int Z), List<GpuDrawInstance>>();
            foreach (var instance in ofKind)
            {
                var key = ((int)MathF.Floor(instance.Position.X / cellSize), (int)MathF.Floor(instance.Position.Z / cellSize));
                if (!byCell.TryGetValue(key, out var list))
                    byCell[key] = list = [];
                list.Add(instance);
            }
            foreach (var list in byCell.Values)
            {
                var cellIndex = (uint)cells.Count;
                var min = new Vector3(float.MaxValue);
                var max = new Vector3(float.MinValue);
                var first = instances.Count;
                foreach (var instance in list)
                {
                    var sphere = InstanceTemplates.Sphere(instance);
                    var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
                    min = Vector3.Min(min, center - new Vector3(sphere.W));
                    max = Vector3.Max(max, center + new Vector3(sphere.W));
                    instances.Add(instance with { Cell = cellIndex });
                }
                while (instances.Count % GroupSize != 0)
                    instances.Add(default);
                for (var g = first / GroupSize; g < instances.Count / GroupSize; g++)
                    groups.AddRange([cellIndex, segmentIndex]);
                cells.Add(new GpuCullCell { Min = min, Max = max, First = (uint)first, Count = (uint)list.Count });
            }
            AddStaticSegment(kind, firstGroup);
        }

        if (grassSlots > 0 && grassSlotCapacity > 0)
        {
            layout.GrassFirstInstance = instances.Count;
            layout.GrassFirstCell = cells.Count;
            layout.GrassSlots = grassSlots;
            layout.GrassSlotCapacity = grassSlotCapacity;
            layout.GrassSegment = segments.Count;
            var segmentIndex = (uint)segments.Count;
            var firstGroup = groups.Count / 2;
            for (var slot = 0; slot < grassSlots; slot++)
            {
                var cellIndex = (uint)cells.Count;
                cells.Add(new GpuCullCell { First = (uint)instances.Count, Count = 0 });
                for (var g = 0; g < grassSlotCapacity / GroupSize; g++)
                    groups.AddRange([cellIndex, segmentIndex]);
                for (var i = 0; i < grassSlotCapacity; i++)
                    instances.Add(default);
            }
            var groupCount = groups.Count / 2 - firstGroup;
            var main = AddDraw(InstanceKind.Blade, "main", groupCount * GroupSize);
            var alt = AddDraw(InstanceKind.Blade, "alt", groupCount * GroupSize);
            segments.Add(new GpuCullSegment { FirstGroup = (uint)firstGroup, GroupCount = (uint)groupCount, Kind = (uint)InstanceKind.Blade, MaxDistance = float.MaxValue, DrawMain = main, DrawAlt = alt, DrawShadow = NoDraw });
        }

        layout.Instances = [.. instances];
        layout.Cells = [.. cells];
        layout.Groups = [.. groups];
        layout.Segments = [.. segments];
        layout.Draws = [.. draws];
        layout.DrawKinds = [.. drawKinds];
        layout.DrawNames = [.. drawNames];
        return layout;
    }
}
