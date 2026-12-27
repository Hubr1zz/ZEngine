using System.Numerics;
using System.Runtime.InteropServices;
using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// WGSL <c>Run</c> of mesh_cull.wgsl (32 bytes): consecutive slots of one mesh and one material, drawn by one indirect
/// draw per view. <see cref="ArgsMain"/> / <see cref="ArgsShadow"/> are its draws in the main and shadow argument
/// arrays (<see cref="None"/> = not drawn there).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuMeshRun
{
    public const uint None = 0xFFFFFFFF;

    public uint FirstSlot;
    public uint Count;
    public uint FirstIndex;
    public uint IndexCount;
    public uint BaseVertex;
    public uint ArgsMain;
    public uint ArgsShadow;
    public uint Pad;
}

/// <summary>WGSL <c>MeshCull</c> uniform (176 bytes) of mesh_cull.wgsl.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct MeshCullUniforms
{
    /// <summary>View-projection the pyramid of the first phase was rendered with (previous frame, jittered).</summary>
    public Matrix4x4 PrevViewProj;
    /// <summary>This frame's jittered view-projection (second phase, against this frame's pyramid).</summary>
    public Matrix4x4 ViewProj;
    public Vector2 HizSize;
    public uint HizLevels;
    /// <summary>1 = the first phase tests occlusion (cull.enabled, cull.occlusion and a usable pyramid).</summary>
    public uint HizValid;
    public uint Words;
    public uint Capacity;
    public uint RunCount;
    /// <summary>cull.enabled: 0 = every live slot is visible in the main view, every live casting slot in every shadow view.</summary>
    public uint Enabled;
    public uint LateView;
    public uint ShadowRuns;
    public uint ShadowArgsBase;
    public uint LateArgsBase;
}

/// <summary>
/// Consecutive main-view draws with one material bind group: one MultiDrawIndexedIndirect. <paramref name="OneSided"/>: back
/// faces need not be drawn (the material is not <see cref="Material.DoubleSided"/> and no instance is mirrored).
/// <paramref name="HasLods"/>: its instances have several levels of detail, which can fade into each other.
/// </summary>
public readonly record struct MeshDrawGroup(nint BindGroup, uint First, uint Count, bool OneSided, bool HasLods);

/// <summary>
/// GPU-driven mesh draws: the instance slots (<see cref="GpuMeshInstance"/>, bounding spheres, slot flags bit 0 live,
/// bit 1 casts shadows, bits 2-5 the level of detail (<see cref="MeshLodMath"/>), bits 8.. the index of a moving instance's previous transform plus one), handed out in ranges by a <see cref="RangeAllocator"/> and doubled by GPU copy when full; the
/// run table (static scene instances sorted by material, mesh and scene index, plus the runs of the visible streamed
/// batches), rebuilt only when its content changed; the material bind groups of the scene materials; and the per-frame
/// cull state of mesh_cull.wgsl (planes of the main and shadow views, bit sets, prefix sums, visible lists, indirect
/// arguments). Main-view draw order is (material, source, run within source): static instances by scene index,
/// streamed batches by their place in <see cref="StreamedGeometry.Visible"/>, never by slot. Every reallocation counts
/// <see cref="Generation"/> up; passes rebuild their bind groups when it changed. Scene instances moved through
/// <see cref="MoveInstance"/> are dynamic (<see cref="MeshMotionTable"/>): <see cref="MotionBuffer"/> holds the transform
/// each was drawn with in the previous frame, for the motion vectors of geometry.wgsl; static slots (streamed batches
/// included) have none and cost nothing there. An instance of a mesh with <see cref="Mesh.Lods"/> has a slot per level,
/// each in the run of its level; the cull keeps the level that fits its size on screen (mesh_lod.wgsl). A steady frame
/// allocates nothing.
/// </summary>
public sealed unsafe partial class MeshDrawResources : IDisposable
{
    /// <summary>Bytes per draw in <see cref="ArgsBuffer"/> (DrawIndexedIndirect).</summary>
    public const int ArgsStride = 20;

    /// <summary>GPU bytes one slot costs: instance record, bounding sphere and flags.</summary>
    public const int SlotBytes = 64 + 16 + 4;

    /// <summary>Bytes per dynamic instance in <see cref="MotionBuffer"/> (<see cref="GpuMeshMotion"/>).</summary>
    public const int MotionStride = 48;

    private const int RunStride = 32;

    private static readonly Comparison<RunSource> _order = Compare;

    private readonly GpuDevice _gpu;
    private readonly SceneResources _scene;
    private readonly RangeAllocator _slots;
    private readonly List<StaticRun> _staticRuns = [];
    private readonly List<RunSource> _sources = [];
    private readonly MeshMotionTable _motion = new();
    private int _motionCapacity = 1;
    private uint[] _flags;
    private bool[] _mirrored;   // per slot: the transform turns the triangles inside out
    private Place[] _places = [];   // per scene instance
    private readonly List<int> _movers = [];   // scene instance of every entry of _motion
    private int[] _foliage = [];
    private uint _staticStart;
    private uint _staticCount;
    private GpuMeshRun[] _runs = [];
    private MeshDrawGroup[] _groups = [];
    private nint[] _materialGroups = [];
    private int _version = 1;
    private int _builtVersion;
    private uint _runCapacity;
    private uint _argsCapacity;
    private int _viewSlots;
    private Vector4[] _planes = [];
    private MeshCullUniforms _cull;
    private MeshLodUniforms _lod;
    private ulong _argsStatsBytes;
    private int _shadowViews;
    private int _cullViews;
    private int _shadowBudget;

    /// <param name="capacity">Slots before the table grows (rounded up to a multiple of 32).</param>
    public MeshDrawResources(GpuDevice gpu, SceneResources scene, uint capacity)
    {
        _gpu = gpu;
        _scene = scene;
        capacity = RoundSlots(Math.Max(capacity, 32u));
        _slots = new RangeAllocator(capacity);
        _flags = new uint[capacity];
        _mirrored = new bool[capacity];
        var fragment = WGPU.WGPUShaderStage_Fragment;
        MaterialLayout = GpuHelpers.CreateBindGroupLayout(gpu, "geometry.material.bgl",
        [
            GpuHelpers.TextureLayout(0, fragment, WGPUTextureSampleType.Float),
            GpuHelpers.TextureLayout(1, fragment, WGPUTextureSampleType.Float),
            GpuHelpers.TextureLayout(2, fragment, WGPUTextureSampleType.Float),
            GpuHelpers.SamplerLayout(3, fragment),
        ]);
        InstanceBuffer = gpu.CreateBuffer("mesh.instances", (ulong)capacity * 64, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopySrc);
        BoundsBuffer = gpu.CreateBuffer("mesh.bounds", (ulong)capacity * 16, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopySrc);
        FlagBuffer = gpu.CreateBuffer("mesh.slot_flags", (ulong)capacity * 4, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopySrc);
        CullBuffer = gpu.CreateBuffer("mesh.cull", (ulong)sizeof(MeshCullUniforms), WGPU.WGPUBufferUsage_Uniform);
        LodBuffer = gpu.CreateBuffer("mesh.lod", (ulong)sizeof(MeshLodUniforms), WGPU.WGPUBufferUsage_Uniform);
        MotionBuffer = gpu.CreateBuffer("mesh.motion", MotionBytes, WGPU.WGPUBufferUsage_Storage);
        _shadowBudget = MeshCullMath.ShadowViewBudget(capacity);
        _viewSlots = Math.Min(8, _shadowBudget);
        CreateViewBuffers();
        EnsureRuns(1);
        EnsureArgs();
    }

    /// <summary>Bind group layout of the material textures (group 1 of geometry.wgsl and geometry_foliage.wgsl).</summary>
    public WGPUBindGroupLayoutImpl* MaterialLayout { get; private set; }

    /// <summary>Instance records (<see cref="GpuMeshInstance"/>, 64 bytes per slot).</summary>
    public WGPUBufferImpl* InstanceBuffer { get; private set; }

    /// <summary>World bounding spheres per slot (vec4: centre, radius).</summary>
    public WGPUBufferImpl* BoundsBuffer { get; private set; }

    /// <summary>Slot flags (u32: bit 0 live, bit 1 casts shadows, bits 2-5 <see cref="MeshLodMath.Flags"/>, bits 8.. <see cref="MeshMotionMath.Flags"/> of a dynamic instance).</summary>
    public WGPUBufferImpl* FlagBuffer { get; private set; }

    /// <summary>Previous-frame transforms of the dynamic instances (<see cref="GpuMeshMotion"/>, one placeholder entry while there are none).</summary>
    public WGPUBufferImpl* MotionBuffer { get; private set; }

    public WGPUBufferImpl* CullBuffer { get; private set; }

    /// <summary><see cref="MeshLodUniforms"/> of the frame, for the cull and the geometry passes.</summary>
    public WGPUBufferImpl* LodBuffer { get; private set; }

    /// <summary>Six planes per cull view (vec4).</summary>
    public WGPUBufferImpl* PlaneBuffer { get; private set; }

    public WGPUBufferImpl* BitBuffer { get; private set; }

    public WGPUBufferImpl* RetestBuffer { get; private set; }

    public WGPUBufferImpl* WordOffsetBuffer { get; private set; }

    public WGPUBufferImpl* RunBuffer { get; private set; }

    /// <summary>Indirect arguments: main draws, then second-phase draws, then per shadow view its shadow draws.</summary>
    public WGPUBufferImpl* ArgsBuffer { get; private set; }

    /// <summary>Slot numbers per view (<see cref="SlotCapacity"/> entries each); also the instance-step vertex buffer the mesh passes read slots from.</summary>
    public WGPUBufferImpl* VisibleBuffer { get; private set; }

    /// <summary>Visible entries per view (u32), written by the cull for statistics and tests.</summary>
    public WGPUBufferImpl* CountBuffer { get; private set; }

    private WGPUBufferImpl* StatsBuffer { get; set; }

    private WGPUBufferImpl* ArgsStatsBuffer { get; set; }

    public uint SlotCapacity => _slots.Capacity;

    public uint SlotsUsed => _slots.Used;

    public uint Words => _slots.Capacity / 32;

    /// <summary>Shadow views the view buffers have room for.</summary>
    public int ViewSlots => _viewSlots;

    public ulong InstanceBytes => (ulong)SlotCapacity * 64;

    public ulong BoundsBytes => (ulong)SlotCapacity * 16;

    public ulong FlagBytes => (ulong)SlotCapacity * 4;

    public ulong MotionBytes => (ulong)_motionCapacity * MotionStride;

    /// <summary>Scene instances that have been moved (<see cref="MoveInstance"/>) and carry a previous transform.</summary>
    public int DynamicCount => _motion.Count;

    /// <summary>Index of scene instance <paramref name="sceneIndex"/> in <see cref="MotionBuffer"/>, or -1 while it is static.</summary>
    public int DynamicIndexOf(int sceneIndex) => _motion.IndexOf(sceneIndex);

    public ulong PlaneBytes => (ulong)(1 + _viewSlots) * 6 * 16;

    public ulong BitBytes => (ulong)Words * (ulong)(_viewSlots + 2) * 4;

    public ulong RetestBytes => (ulong)Words * 4;

    public ulong VisibleBytes => (ulong)SlotCapacity * (ulong)(_viewSlots + 2) * 4;

    public ulong CountBytes => (ulong)(_viewSlots + 2) * 4;

    public ulong RunBytes => (ulong)_runCapacity * RunStride;

    public ulong ArgsBytes => (ulong)_argsCapacity * ArgsStride;

    /// <summary>Counts up whenever a buffer above was replaced (bind groups that reference them rebuild).</summary>
    public int Generation { get; private set; }

    /// <summary>Runs in the main view (all runs) and in the shadow views (the casting ones) of the current table.</summary>
    public int MainRunCount { get; private set; }

    public int ShadowRunCount { get; private set; }

    /// <summary>Live slots of the current table.</summary>
    public int LiveCount { get; private set; }

    /// <summary>Instances of the current table: its live slots without those of the coarser levels.</summary>
    public int InstanceCount { get; private set; }

    /// <summary>The uploaded run table, in main-view draw order.</summary>
    public ReadOnlySpan<GpuMeshRun> Runs => _runs.AsSpan(0, MainRunCount);

    /// <summary>Material groups of the main view: one MultiDrawIndexedIndirect each (a material with mirrored instances can have several).</summary>
    public ReadOnlySpan<MeshDrawGroup> Groups => _groups.AsSpan(0, GroupCount);

    private int GroupCount { get; set; }

    /// <summary>CPU copy of the slot flags as last uploaded.</summary>
    public ReadOnlySpan<uint> Flags => _flags;

    /// <summary>Scene instance indices drawn by the foliage path (live bit 0, not in the run table).</summary>
    public ReadOnlySpan<int> Foliage => _foliage;

    /// <summary>The cull uniforms of the current frame (tests compare against <see cref="MeshCullMath"/>).</summary>
    public MeshCullUniforms CurrentCull => _cull;

    /// <summary>The level of detail uniforms of the current frame.</summary>
    public MeshLodUniforms CurrentLod => _lod;

    /// <summary>Whether two levels of detail can share the pixels in the current frame (lod.fade).</summary>
    public bool IsFading { get; private set; }

    /// <summary>debug.view = lod: every instance in the color of its level.</summary>
    public bool ShowsLevels { get; private set; }

    /// <summary>Cull views of the current frame: the main view and the shadow views with a list of their own.</summary>
    public int CullViewCount => 1 + _cullViews;

    /// <summary>Planes of the current frame's cull views (six each).</summary>
    public ReadOnlySpan<Vector4> CurrentPlanes => _planes.AsSpan(0, CullViewCount * 6);

    /// <summary>u32 entries of the argument array the current frame writes.</summary>
    public int ArgsLength => (2 * MainRunCount + _cullViews * ShadowRunCount) * 5;

    /// <summary>cull.backfaces of the current frame.</summary>
    public bool CullBackFaces { get; private set; }

    /// <summary>Whether the current frame runs the second occlusion phase (the first one tested occlusion).</summary>
    public bool LateActive { get; private set; }

    /// <summary>Shadow views of the last frame past the visible-list budget, drawn from the shared keep-all list.</summary>
    public int UnculledShadowViews { get; private set; }

    /// <summary>When true, every frame copies the visible counts for <see cref="Drawn"/> and <see cref="Culled"/> (bench only).</summary>
    public bool CollectStats { get; set; }

    /// <summary>Instances drawn by the last frame with stats over all views and both phases (0 without stats).</summary>
    public int Drawn { get; private set; }

    /// <summary>Of those, drawn by the second phase.</summary>
    public int LateDrawn { get; private set; }

    /// <summary>Instances x views - first-phase draws - second-phase draws of the last frame with stats.</summary>
    public int Culled { get; private set; }

    /// <summary>What the last frame with stats drew of each level of detail, in the main view (both phases) and in all shadow views.</summary>
    public MeshLevelStats[] Levels { get; } = new MeshLevelStats[Mesh.MaxLevels];

    /// <summary>Slot of scene instance <paramref name="sceneIndex"/>, of its finest level if it has several.</summary>
    public uint SlotOf(int sceneIndex) => _places[sceneIndex].Slot;

    /// <summary>Material bind group of scene material <paramref name="material"/>.</summary>
    public WGPUBindGroupImpl* MaterialGroup(int material) => (WGPUBindGroupImpl*)_materialGroups[material];

    /// <summary>Byte offset of the first argument of main-view draw <paramref name="draw"/>.</summary>
    public static ulong MainArgsOffset(uint draw) => (ulong)draw * ArgsStride;

    /// <summary>Byte offset of the second-phase draw of main draw <paramref name="draw"/>.</summary>
    public ulong LateArgsOffset(uint draw) => ((ulong)_cull.LateArgsBase + draw) * ArgsStride;

    /// <summary>Byte offset of the shadow draws of shadow view <paramref name="shadowView"/> (index into the frame's shadow views).</summary>
    public ulong ShadowArgsOffset(int shadowView) => ((ulong)_cull.ShadowArgsBase + (ulong)(ShadowCullView(shadowView) - 1) * (ulong)ShadowRunCount) * ArgsStride;

    /// <summary>Cull view of shadow view <paramref name="shadowView"/>: its own, or the shared keep-all view past the budget.</summary>
    public int ShadowCullView(int shadowView) => Math.Min(shadowView + 1, _cullViews);

    /// <summary>The run table changes before the next frame (static scene replaced, streamed batches shown, hidden, made or freed).</summary>
    public void MarkRunsChanged() => _version++;

    /// <summary>
    /// Puts the scene's mesh instances into slots: non-foliage ones sorted by (material, mesh, scene index), adjacent ones
    /// of the same mesh and material forming one run per level of detail, then the foliage ones (not live, drawn directly). Also makes the
    /// material bind groups of all scene materials. Called at load and after an editor scene swap.
    /// </summary>
    public void LoadStatic()
    {
        var scene = _scene.Scene;
        _motion.Reset(scene.Instances.Count);
        _movers.Clear();
        if (_staticCount > 0)
            FreeSlots(_staticStart, _staticCount);
        _staticCount = 0;
        ReleaseMaterialGroups();
        CreateMaterialGroups(scene);
        var instances = scene.Instances;
        var plain = new List<int>();
        var foliage = new List<int>();
        for (var i = 0; i < instances.Count; i++)
        {
            if (scene.Materials[instances[i].MaterialIndex].Foliage)
                foliage.Add(i);
            else
                plain.Add(i);
        }
        plain.Sort((a, b) =>
        {
            var byMaterial = instances[a].MaterialIndex.CompareTo(instances[b].MaterialIndex);
            if (byMaterial != 0)
                return byMaterial;
            var byMesh = instances[a].MeshIndex.CompareTo(instances[b].MeshIndex);
            if (byMesh != 0)
                return byMesh;
            return a.CompareTo(b);
        });
        _foliage = [.. foliage];
        _places = new Place[instances.Count];
        var count = (uint)(foliage.Count + plain.Sum(i => LevelsOf(i)));
        _staticStart = AllocateSlots(count);
        _staticCount = count;
        var records = new GpuMeshInstance[count];
        var spheres = new Vector4[count];
        _staticRuns.Clear();
        var next = 0;
        for (var first = 0; first < plain.Count;)
        {
            var (mesh, _, _, material) = instances[plain[first]];
            var same = 1;
            while (first + same < plain.Count && instances[plain[first + same]].MeshIndex == mesh && instances[plain[first + same]].MaterialIndex == material)
                same++;
            var levels = LevelsOf(plain[first]);
            for (var k = 0; k < same; k++)
                _places[plain[first + k]] = new Place(_staticStart + (uint)(next + k), (uint)same, levels);
            for (var level = 0; level < levels; level++)
            {
                _staticRuns.Add(new StaticRun(_staticStart + (uint)next, (uint)same, mesh, material, plain[first], level, levels - 1));
                for (var k = 0; k < same; k++)
                    Fill(plain[first + k]);
            }
            first += same;
        }
        foreach (var i in foliage)
        {
            _places[i] = new Place(_staticStart + (uint)next, 0, 1);
            Fill(i);
        }
        WriteSlots(_staticStart, records, spheres);
        MarkRunsChanged();

        int LevelsOf(int i) => 1 + scene.Meshes[instances[i].MeshIndex].Lods.Count;

        void Fill(int i)
        {
            records[next] = GpuMeshInstance.From(instances[i].World, instances[i].BaseColor, instances[i].MaterialIndex);
            spheres[next++] = Sphere(scene.Meshes[instances[i].MeshIndex], instances[i].World);
        }
    }

    /// <summary>Writes one slot's record and bounding sphere.</summary>
    public void WriteSlot(uint slot, in MeshInstance instance, Mesh mesh)
    {
        var record = GpuMeshInstance.From(instance.World, instance.BaseColor, instance.MaterialIndex);
        _gpu.Write(InstanceBuffer, (ulong)slot * 64, [record]);
        _gpu.Write(BoundsBuffer, (ulong)slot * 16, [Sphere(mesh, instance.World)]);
        if (_mirrored[slot] == record.Mirrored)
            return;
        _mirrored[slot] = record.Mirrored;
        MarkRunsChanged();
    }

    /// <summary>
    /// Scene instance <paramref name="sceneIndex"/> moved to <paramref name="instance"/>'s transform: writes its slots and
    /// makes it dynamic, so the next frames write its own motion into gbuffer.motion (none in the frame it first moves,
    /// reappears after being scaled to 0, or with <paramref name="teleport"/>). Foliage instances stay static: their
    /// shader moves the vertices itself.
    /// </summary>
    public void MoveInstance(int sceneIndex, in MeshInstance instance, Mesh mesh, bool teleport)
    {
        var place = _places[sceneIndex];
        for (var level = 0; level < place.Levels; level++)
            WriteSlot(place.At(level), instance, mesh);
        if (_scene.Scene.Materials[instance.MaterialIndex].Foliage)
            return;
        if (!_motion.Move(sceneIndex, place.Slot, instance.World, teleport))
            return;
        _movers.Add(sceneIndex);
        // Newly dynamic: the run table may already be built for this frame, so the flags of its slots go up on their own.
        for (var level = 0; level < place.Levels; level++)
        {
            var slot = place.At(level);
            _flags[slot] |= MeshMotionMath.Flags(_motion.IndexOf(sceneIndex));
            _gpu.Write(FlagBuffer, (ulong)slot * 4, [_flags[slot]]);
        }
    }

    /// <summary>Writes consecutive slots from <paramref name="first"/>.</summary>
    public void WriteSlots(uint first, ReadOnlySpan<GpuMeshInstance> records, ReadOnlySpan<Vector4> spheres)
    {
        _gpu.Write(InstanceBuffer, (ulong)first * 64, records);
        _gpu.Write(BoundsBuffer, (ulong)first * 16, spheres);
        for (var i = 0; i < records.Length; i++)
            _mirrored[first + i] = records[i].Mirrored;
    }

    public static Vector4 Sphere(Mesh mesh, in Matrix4x4 world) => MeshCullMath.Sphere(mesh.CullMin, mesh.CullMax, world);

    /// <summary>Reserves <paramref name="count"/> consecutive slots (not live until a run table includes them), doubling the table when full.</summary>
    public uint AllocateSlots(uint count)
    {
        if (_slots.TryAllocate(count, out var start))
            return start;
        var capacity = RoundSlots((uint)Math.Min(Math.Max((ulong)_slots.Capacity * 2, (ulong)_slots.Capacity + count), uint.MaxValue));
        var limit = Math.Min(_gpu.MaxStorageBindingSize / 64, MeshCullMath.VisibleBudget / 12);
        if (capacity > limit)
            throw new InvalidOperationException($"mesh slots: {_slots.Capacity} in use and {count} more do not fit into {limit} slots");
        GrowSlots(capacity);
        _slots.TryAllocate(count, out start);
        return start;
    }

    /// <summary>Gives slots back; they stop being drawn from the next run table on.</summary>
    public void FreeSlots(uint start, uint count)
    {
        _slots.Free(start, count);
        Array.Clear(_flags, (int)start, (int)count);
        MarkRunsChanged();
    }

    /// <summary>
    /// Rebuilds and uploads the run table, groups and slot flags when something changed since the last call
    /// (<see cref="MarkRunsChanged"/>); a steady frame returns at once. Streamed batches count only while they are in
    /// <paramref name="streamed"/>'s <see cref="StreamedGeometry.Visible"/> list.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void PrepareRuns(StreamedGeometry? streamed)
    {
        if (_builtVersion != _version)
            RebuildRuns(streamed);
    }

    private void RebuildRuns(StreamedGeometry? streamed)
    {
        _builtVersion = _version;
        _sources.Clear();
        var scene = _scene.Scene;
        foreach (var run in _staticRuns)
        {
            var material = scene.Materials[run.Material];
            var range = _scene.RangeOf(run.Mesh, run.Level);
            if (range.IsEmpty)
                continue;
            _sources.Add(new RunSource(run.FirstSlot, run.Count, range, run.Material, _materialGroups[run.Material], !material.Emissive && material.CastsShadows, 0, run.Key, run.Level, run.Level, run.Last));
        }
        if (streamed != null)
        {
            var visible = streamed.Visible;
            for (var b = 0; b < visible.Count; b++)
            {
                var batch = visible[b];
                for (var k = 0; k < batch.Runs.Length; k++)
                {
                    var run = batch.Runs[k];
                    var material = batch.Materials[run.Material];
                    var range = run.Mesh.Ranges[run.Level];
                    if (range.IsEmpty || material == null || material.Group == null)
                        continue;
                    _sources.Add(new RunSource(batch.FirstSlot + run.FirstSlot, run.Count, range, batch.SceneMaterials[run.Material], (nint)material.Group, material.CastsShadows, 1, b, k, run.Level, run.Mesh.Ranges.Length - 1));
                }
            }
        }
        _sources.Sort(_order);
        Array.Clear(_flags);
        if (_runs.Length < _sources.Count)
        {
            _runs = new GpuMeshRun[Math.Max(_sources.Count, _runs.Length * 2)];
            _groups = new MeshDrawGroup[_runs.Length];
        }
        var shadow = 0u;
        var live = 0;
        var placed = 0;
        GroupCount = 0;
        for (var i = 0; i < _sources.Count; i++)
        {
            var source = _sources[i];
            var flags = source.Casts ? MeshCullMath.Live | MeshCullMath.Casts : MeshCullMath.Live;
            Array.Fill(_flags, flags | MeshLodMath.Flags(source.Level, source.Last), (int)source.FirstSlot, (int)source.Count);
            live += (int)source.Count;
            if (source.Level == 0)
                placed += (int)source.Count;
            var argsShadow = GpuMeshRun.None;
            if (source.Casts)
                argsShadow = shadow++;
            _runs[i] = new GpuMeshRun { FirstSlot = source.FirstSlot, Count = source.Count, FirstIndex = source.Range.FirstIndex, IndexCount = source.Range.IndexCount, BaseVertex = source.Range.BaseVertex, ArgsMain = (uint)i, ArgsShadow = argsShadow };
            var oneSided = !scene.Materials[source.Material].DoubleSided && !_mirrored.AsSpan((int)source.FirstSlot, (int)source.Count).Contains(true);
            var last = GroupCount > 0 ? _groups[GroupCount - 1] : default;
            if (GroupCount > 0 && last.BindGroup == source.Group && last.OneSided == oneSided && last.HasLods == source.Last > 0)
            {
                _groups[GroupCount - 1] = last with { Count = last.Count + 1 };
                continue;
            }
            _groups[GroupCount++] = new MeshDrawGroup(source.Group, (uint)i, 1, oneSided, source.Last > 0);
        }
        for (var d = 0; d < _motion.Count; d++)
        {
            var place = _places[_movers[d]];
            for (var level = 0; level < place.Levels; level++)
                _flags[place.At(level)] |= MeshMotionMath.Flags(d);
        }
        MainRunCount = _sources.Count;
        ShadowRunCount = (int)shadow;
        LiveCount = live;
        InstanceCount = placed;
        EnsureRuns((uint)MainRunCount);
        _gpu.Write<GpuMeshRun>(RunBuffer, 0, _runs.AsSpan(0, MainRunCount));
        _gpu.Write<uint>(FlagBuffer, 0, _flags);
        EnsureArgs();
    }

    /// <summary>
    /// Per-frame CPU work before the passes: the planes of the main view (<paramref name="viewProj"/>, the jittered raster
    /// matrix) and of every shadow view (past the visible-list budget one shared keep-all view), the occlusion decision
    /// and the cull and level of detail uniforms (<paramref name="camera"/>: the main camera); and the previous transforms of the instances that moved. Allocation-free unless the view
    /// buffers have to grow.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Prepare(RenderSettings settings, Vector3 camera, in Matrix4x4 viewProj, ShadowFrame shadows, GpuDrivenResources gpuDriven)
    {
        UploadMotion();
        CullBackFaces = settings.CullBackFaces;
        _shadowViews = shadows.Views.Count;
        _cullViews = Math.Min(_shadowViews, _shadowBudget);
        UnculledShadowViews = 0;
        if (_shadowViews > _shadowBudget)
            UnculledShadowViews = _shadowViews - _cullViews + 1;
        EnsureViews(_cullViews);
        MeshCullMath.Planes(viewProj, _planes.AsSpan(0, 6));
        for (var v = 1; v <= _cullViews; v++)
        {
            var planes = _planes.AsSpan(v * 6, 6);
            if (UnculledShadowViews > 0 && v == _cullViews)
                planes.Fill(MeshCullMath.KeepAll);
            else
                MeshCullMath.Planes(shadows.Views[v - 1].ViewProj, planes);
        }
        _gpu.Write<Vector4>(PlaneBuffer, 0, _planes.AsSpan(0, CullViewCount * 6));
        var occlusion = settings.CullEnabled && settings.CullOcclusion && gpuDriven.HizHistoryValid;
        LateActive = occlusion && MainRunCount > 0;
        var (width, height) = gpuDriven.HizDepthSize;
        _cull = new MeshCullUniforms
        {
            PrevViewProj = gpuDriven.HizViewProj,
            ViewProj = viewProj,
            HizSize = new Vector2(width, height),
            HizLevels = (uint)Math.Max(gpuDriven.HizLevelCount, 1),
            HizValid = occlusion ? 1u : 0u,
            Words = Words,
            Capacity = SlotCapacity,
            RunCount = (uint)MainRunCount,
            Enabled = settings.CullEnabled ? 1u : 0u,
            LateView = (uint)_cullViews + 1,
            ShadowRuns = (uint)ShadowRunCount,
            ShadowArgsBase = 2 * (uint)MainRunCount,
            LateArgsBase = (uint)MainRunCount,
        };
        _gpu.Write(CullBuffer, _cull);
        // The shared keep-all view draws the levels of the picture: local lights use it too.
        var cascades = UnculledShadowViews > 0 ? Math.Min(shadows.CascadeCount, _cullViews - 1) : shadows.CascadeCount;
        _lod = MeshLodUniforms.From(settings.Lod, camera, settings.FovDegrees, cascades);
        _gpu.Write(LodBuffer, _lod);
        IsFading = settings.Lod.IsFading;
        ShowsLevels = settings.DebugView == DebugView.Lod;
    }

    /// <summary>Copies the visible counts and the indirect arguments for <see cref="ReadStats"/> (after the frame's passes).</summary>
    public void EncodeStats(WGPUCommandEncoderImpl* encoder)
    {
        if (!CollectStats || MainRunCount == 0)
            return;
        WGPU.CommandEncoderCopyBufferToBuffer(encoder, CountBuffer, 0, StatsBuffer, 0, CountBytes);
        if (_argsStatsBytes < ArgsBytes)
        {
            Release(ArgsStatsBuffer);
            _argsStatsBytes = ArgsBytes;
            ArgsStatsBuffer = _gpu.CreateBuffer("mesh.args_stats", ArgsBytes, WGPU.WGPUBufferUsage_MapRead);
        }
        WGPU.CommandEncoderCopyBufferToBuffer(encoder, ArgsBuffer, 0, ArgsStatsBuffer, 0, (ulong)ArgsLength * 4);
    }

    /// <summary>Blocks until the copies are readable and fills <see cref="Drawn"/>, <see cref="LateDrawn"/>, <see cref="Culled"/> and <see cref="Levels"/>.</summary>
    public void ReadStats()
    {
        if (!CollectStats)
            return;
        Drawn = 0;
        LateDrawn = 0;
        Culled = 0;
        Array.Clear(Levels);
        if (MainRunCount == 0)
            return;
        var bytes = (nuint)CountBytes;
        if (!WgpuUtil.MapReadSync(_gpu.Instance, _gpu.Device, StatsBuffer, 0, bytes, out var message))
            throw new InvalidOperationException($"mesh stats map failed: {message}");
        try
        {
            var counts = (uint*)WGPU.BufferGetConstMappedRange(StatsBuffer, 0, bytes);
            var first = (long)counts[0];
            for (var v = 0; v < _shadowViews; v++)
                first += counts[ShadowCullView(v)];
            var late = LateActive ? (long)counts[_cullViews + 1] : 0;
            Drawn = (int)(first + late);
            LateDrawn = (int)late;
            // Around a switch an instance is drawn twice.
            Culled = (int)Math.Max((long)InstanceCount * (1 + _shadowViews) - first - late, 0);
        }
        finally
        {
            WGPU.BufferUnmap(StatsBuffer);
        }
        ReadLevels();
    }

    private void ReadLevels()
    {
        var bytes = (nuint)ArgsLength * 4;
        if (!WgpuUtil.MapReadSync(_gpu.Instance, _gpu.Device, ArgsStatsBuffer, 0, bytes, out var message))
            throw new InvalidOperationException($"mesh stats map failed: {message}");
        try
        {
            var args = (uint*)WGPU.BufferGetConstMappedRange(ArgsStatsBuffer, 0, bytes);
            foreach (ref readonly var run in Runs)
            {
                ref var stats = ref Levels[MeshLodMath.LevelOf(_flags[run.FirstSlot])];
                Count(MeshCullMath.Draw(run, 0, _cull), ref stats.Draws, ref stats.Triangles);
                if (LateActive)
                    Count(MeshCullMath.Draw(run, _cullViews + 1, _cull), ref stats.Draws, ref stats.Triangles);
                for (var v = 0; v < _shadowViews && run.ArgsShadow != GpuMeshRun.None; v++)
                    Count(MeshCullMath.Draw(run, ShadowCullView(v), _cull), ref stats.ShadowDraws, ref stats.ShadowTriangles);
            }

            void Count(uint draw, ref long draws, ref long triangles)
            {
                draws += args[draw * 5 + 1];
                triangles += (long)args[draw * 5] / 3 * args[draw * 5 + 1];
            }
        }
        finally
        {
            WGPU.BufferUnmap(ArgsStatsBuffer);
        }
    }

    /// <summary>After the frame's moves: uploads the previous transforms that changed (nothing while no instance moves).</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    private void UploadMotion()
    {
        if (!_motion.Advance(out var first, out var count))
            return;
        if (_motion.Capacity > _motionCapacity)
        {
            Release(MotionBuffer);
            _motionCapacity = _motion.Capacity;
            MotionBuffer = _gpu.CreateBuffer("mesh.motion", MotionBytes, WGPU.WGPUBufferUsage_Storage);
            Generation++;
            first = 0;
            count = _motion.Count;
        }
        _gpu.Write(MotionBuffer, (ulong)first * MotionStride, _motion.Previous.Slice(first, count));
    }

    private static int Compare(RunSource a, RunSource b)
    {
        var byMaterial = a.Material.CompareTo(b.Material);
        if (byMaterial != 0)
            return byMaterial;
        var byKind = a.Kind.CompareTo(b.Kind);
        if (byKind != 0)
            return byKind;
        var byKey = a.Key.CompareTo(b.Key);
        if (byKey != 0)
            return byKey;
        return a.Index.CompareTo(b.Index);
    }

    private static uint RoundSlots(uint count) => (count + 31) / 32 * 32;

    private void CreateMaterialGroups(Scene scene)
    {
        var materials = scene.Materials;
        _materialGroups = new nint[materials.Count];
        for (var i = 0; i < materials.Count; i++)
        {
            var material = materials[i];
            _materialGroups[i] = (nint)GpuHelpers.CreateBindGroup(_gpu, $"material.{material.Name}", MaterialLayout,
            [
                GpuHelpers.TextureEntry(0, _scene.TextureView(material.BaseColorTexture, SceneResources.DefaultTexture.White)),
                GpuHelpers.TextureEntry(1, _scene.TextureView(material.NormalTexture, SceneResources.DefaultTexture.FlatNormal)),
                GpuHelpers.TextureEntry(2, _scene.TextureView(material.OcclusionTexture, SceneResources.DefaultTexture.WhiteLinear)),
                GpuHelpers.SamplerEntry(3, _scene.MaterialSampler),
            ]);
        }
    }

    private void ReleaseMaterialGroups()
    {
        foreach (var group in _materialGroups)
            WGPU.BindGroupRelease((WGPUBindGroupImpl*)group);
        _materialGroups = [];
    }

    /// <summary>Replaces the slot buffers by larger ones holding the old contents (GPU copy, submitted at once) and remakes the per-view buffers.</summary>
    private void GrowSlots(uint capacity)
    {
        var instances = _gpu.CreateBuffer("mesh.instances", (ulong)capacity * 64, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopySrc);
        var bounds = _gpu.CreateBuffer("mesh.bounds", (ulong)capacity * 16, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopySrc);
        var flags = _gpu.CreateBuffer("mesh.slot_flags", (ulong)capacity * 4, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopySrc);
        var encoder = WGPU.DeviceCreateCommandEncoder(_gpu.Device, null);
        WGPU.CommandEncoderCopyBufferToBuffer(encoder, InstanceBuffer, 0, instances, 0, InstanceBytes);
        WGPU.CommandEncoderCopyBufferToBuffer(encoder, BoundsBuffer, 0, bounds, 0, BoundsBytes);
        WGPU.CommandEncoderCopyBufferToBuffer(encoder, FlagBuffer, 0, flags, 0, FlagBytes);
        var commands = WGPU.CommandEncoderFinish(encoder, null);
        WGPU.CommandEncoderRelease(encoder);
        WGPU.QueueSubmit(_gpu.Queue, 1, &commands);
        WGPU.CommandBufferRelease(commands);
        Release(InstanceBuffer);
        Release(BoundsBuffer);
        Release(FlagBuffer);
        InstanceBuffer = instances;
        BoundsBuffer = bounds;
        FlagBuffer = flags;
        Array.Resize(ref _flags, (int)capacity);
        Array.Resize(ref _mirrored, (int)capacity);
        _slots.Grow(capacity);
        _shadowBudget = MeshCullMath.ShadowViewBudget(capacity);
        _viewSlots = Math.Min(_viewSlots, _shadowBudget);
        ReleaseViewBuffers();
        CreateViewBuffers();
        MarkRunsChanged();
        Generation++;
    }

    private void EnsureViews(int shadowViews)
    {
        if (shadowViews <= _viewSlots)
            return;
        _viewSlots = Math.Min(Math.Max(shadowViews, _viewSlots * 2), _shadowBudget);
        ReleaseViewBuffers();
        CreateViewBuffers();
        EnsureArgs();
        Generation++;
    }

    private void CreateViewBuffers()
    {
        var storage = WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopySrc;
        _planes = new Vector4[(1 + _viewSlots) * 6];
        PlaneBuffer = _gpu.CreateBuffer("mesh.planes", PlaneBytes, WGPU.WGPUBufferUsage_Storage);
        BitBuffer = _gpu.CreateBuffer("mesh.bits", BitBytes, storage);
        WordOffsetBuffer = _gpu.CreateBuffer("mesh.word_offsets", BitBytes, storage);
        RetestBuffer = _gpu.CreateBuffer("mesh.retest", RetestBytes, storage);
        VisibleBuffer = _gpu.CreateBuffer("mesh.visible", VisibleBytes, storage | WGPU.WGPUBufferUsage_Vertex);
        CountBuffer = _gpu.CreateBuffer("mesh.counts", CountBytes, storage);
        StatsBuffer = _gpu.CreateBuffer("mesh.stats", CountBytes, WGPU.WGPUBufferUsage_MapRead);
    }

    private void ReleaseViewBuffers()
    {
        Release(PlaneBuffer);
        Release(BitBuffer);
        Release(WordOffsetBuffer);
        Release(RetestBuffer);
        Release(VisibleBuffer);
        Release(CountBuffer);
        Release(StatsBuffer);
        PlaneBuffer = BitBuffer = WordOffsetBuffer = RetestBuffer = VisibleBuffer = CountBuffer = StatsBuffer = null;
    }

    private void EnsureRuns(uint count)
    {
        if (count <= _runCapacity && RunBuffer != null)
            return;
        Release(RunBuffer);
        _runCapacity = Math.Max(Math.Max(count, _runCapacity * 2), 64u);
        RunBuffer = _gpu.CreateBuffer("mesh.runs", RunBytes, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopySrc);
        Generation++;
    }

    private void EnsureArgs()
    {
        var draws = (uint)Math.Max(2 * MainRunCount + _viewSlots * ShadowRunCount, 1);
        if (draws <= _argsCapacity && ArgsBuffer != null)
            return;
        Release(ArgsBuffer);
        _argsCapacity = Math.Max(Math.Max(draws, _argsCapacity * 2), 64u);
        ArgsBuffer = _gpu.CreateBuffer("mesh.args", ArgsBytes, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_Indirect | WGPU.WGPUBufferUsage_CopySrc);
        Generation++;
    }

    private static void Release(WGPUBufferImpl* buffer)
    {
        if (buffer != null)
            WGPU.BufferRelease(buffer);
    }

    public void Dispose()
    {
        ReleaseMaterialGroups();
        ReleaseViewBuffers();
        Release(InstanceBuffer);
        Release(BoundsBuffer);
        Release(FlagBuffer);
        Release(CullBuffer);
        Release(LodBuffer);
        Release(ArgsStatsBuffer);
        Release(MotionBuffer);
        Release(RunBuffer);
        Release(ArgsBuffer);
        InstanceBuffer = BoundsBuffer = FlagBuffer = CullBuffer = LodBuffer = ArgsStatsBuffer = MotionBuffer = RunBuffer = ArgsBuffer = null;
        if (MaterialLayout != null)
            WGPU.BindGroupLayoutRelease(MaterialLayout);
        MaterialLayout = null;
    }

    /// <summary>Slots of a scene instance: one per level of detail, <paramref name="Stride"/> apart.</summary>
    private readonly record struct Place(uint Slot, uint Stride, int Levels)
    {
        public uint At(int level) => Slot + (uint)level * Stride;
    }

    private readonly record struct StaticRun(uint FirstSlot, uint Count, int Mesh, int Material, int Key, int Level, int Last);

    private readonly record struct RunSource(uint FirstSlot, uint Count, MeshRange Range, int Material, nint Group, bool Casts, int Kind, int Key, int Index, int Level, int Last);
}

/// <summary>Instances and triangles of one level of detail in a frame (<see cref="MeshDrawResources.Levels"/>).</summary>
public struct MeshLevelStats
{
    public long Draws;
    public long Triangles;
    public long ShadowDraws;
    public long ShadowTriangles;
}
