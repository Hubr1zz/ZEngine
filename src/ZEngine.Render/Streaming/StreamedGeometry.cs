using System.Numerics;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>A mesh with its levels of detail in the shared <see cref="MeshPool"/> that can be used by several <see cref="StreamedBatch"/>es.</summary>
public sealed class StreamedMesh : IDisposable
{
    private readonly StreamedGeometry _owner;

    internal StreamedMesh(StreamedGeometry owner, MeshRange[] ranges, Vector3 cullMin, Vector3 cullMax)
    {
        _owner = owner;
        Ranges = ranges;
        CullMin = cullMin;
        CullMax = cullMax;
        Bytes = ranges.Sum(range => (long)range.VertexCount * Mesh.Stride + (long)range.IndexCount * sizeof(uint));
    }

    /// <summary>Vertex and index bytes in the pool (0 when the pool had no room: the mesh is not drawn).</summary>
    public long Bytes { get; }

    /// <summary>One per level, finest first.</summary>
    internal MeshRange[] Ranges { get; }

    internal Vector3 CullMin { get; }

    internal Vector3 CullMax { get; }

    public void Dispose()
    {
        foreach (var range in Ranges)
            _owner.Free(range);
        Array.Clear(Ranges);
        _owner.Count(-Bytes);
    }
}

/// <summary>A texture with its mips on the GPU.</summary>
public sealed class StreamedTexture : IDisposable
{
    private readonly StreamedGeometry _owner;

    internal StreamedTexture(StreamedGeometry owner, GpuTexture texture, long bytes)
    {
        _owner = owner;
        Texture = texture;
        Bytes = bytes;
    }

    public long Bytes { get; }

    internal GpuTexture Texture { get; }

    public void Dispose()
    {
        Texture.Dispose();
        _owner.Count(-Bytes);
    }
}

/// <summary>The texture bindings of one scene material.</summary>
public sealed unsafe class StreamedMaterial : IDisposable
{
    private readonly StreamedGeometry _owner;

    internal StreamedMaterial(StreamedGeometry owner, int index, nint group, bool castsShadows)
    {
        _owner = owner;
        Index = index;
        Group = (WGPUBindGroupImpl*)group;
        CastsShadows = castsShadows;
    }

    /// <summary>Index into <see cref="Scene.Materials"/>.</summary>
    public int Index { get; }

    internal bool CastsShadows { get; }

    internal WGPUBindGroupImpl* Group { get; private set; }

    public void Dispose()
    {
        WGPU.BindGroupRelease(Group);
        Group = null;
        _owner.MarkVisibleChanged();
    }
}

/// <summary>One draw of a <see cref="StreamedBatch"/>; <paramref name="Material"/> counts into the batch's materials.</summary>
public readonly record struct StreamedDraw(StreamedMesh Mesh, int Material, Matrix4x4 World, Vector4 BaseColor);

/// <summary>Consecutive slots of a batch with one level of one mesh and one batch material (<see cref="StreamedBatch.Materials"/> index).</summary>
internal readonly record struct StreamedRun(StreamedMesh Mesh, int Level, int Material, uint FirstSlot, uint Count);

/// <summary>
/// Placed meshes that appear and disappear together: a contiguous range of mesh instance slots
/// (<see cref="MeshDrawResources"/>, written once at creation) and its runs. Drawn while it is in
/// <see cref="StreamedGeometry.Visible"/>. Does not own its meshes and materials.
/// </summary>
public sealed class StreamedBatch : IDisposable
{
    private readonly StreamedGeometry _owner;

    internal StreamedBatch(StreamedGeometry owner, uint firstSlot, uint slotCount, StreamedRun[] runs, int[] sceneMaterials, Vector3 min, Vector3 max, long bytes)
    {
        _owner = owner;
        FirstSlot = firstSlot;
        SlotCount = slotCount;
        Runs = runs;
        SceneMaterials = sceneMaterials;
        Min = min;
        Max = max;
        Bytes = bytes;
        Materials = new StreamedMaterial[sceneMaterials.Length];
    }

    /// <summary>Set by the owner before the batch is shown, and again whenever a material was made anew.</summary>
    public StreamedMaterial[] Materials { get; }

    public Vector3 Min { get; }

    public Vector3 Max { get; }

    /// <summary>GPU bytes of its slots (<see cref="MeshDrawResources.SlotBytes"/> each).</summary>
    public long Bytes { get; }

    internal uint FirstSlot { get; }

    internal uint SlotCount { get; }

    internal StreamedRun[] Runs { get; }

    /// <summary>Scene material index of every batch material.</summary>
    internal int[] SceneMaterials { get; }

    public void Dispose()
    {
        _owner.FreeSlots(FirstSlot, SlotCount);
        _owner.Count(-Bytes);
    }
}

/// <summary>
/// GPU side of a streamed world: makes meshes (ranges of the shared <see cref="MeshPool"/>), textures, materials and
/// batches (ranges of the mesh instance slots) while the renderer runs and counts their bytes. The <see cref="Visible"/>
/// batches go into the run table of <see cref="MeshDrawResources"/> (in list order) and are drawn, culled per view, by
/// the same GPU-driven passes as the fixed meshes. Dressing goes into the room the scene keeps for it
/// (<see cref="CreateCards"/>, <see cref="ShowDecals"/>). Whoever makes a resource disposes it, before this object
/// (<see cref="IStreamedScene.Release"/>). Render thread only.
/// </summary>
public sealed unsafe class StreamedGeometry : IDisposable
{
    private readonly GpuDevice _gpu;
    private readonly SceneResources _scene;
    private readonly GpuDrivenResources _gpuDriven;
    private readonly RainResources _rain;
    private readonly TextWriter _log;
    private readonly StreamedProbes? _realtime;

    internal StreamedGeometry(GpuDevice gpu, SceneResources scene, GpuDrivenResources gpuDriven, RainResources rain, StreamedProbes? realtime, TextWriter log)
    {
        _realtime = realtime;
        _gpu = gpu;
        _scene = scene;
        _gpuDriven = gpuDriven;
        _rain = rain;
        _log = log;
    }

    /// <summary>What is drawn, in drawing order (call <see cref="MarkVisibleChanged"/> after changing it).</summary>
    public List<StreamedBatch> Visible { get; } = [];

    /// <summary>GPU memory of everything made here and not disposed yet.</summary>
    public long Bytes { get; private set; }

    /// <summary>Bytes sent to the GPU since the last <see cref="Update"/> began.</summary>
    public long UploadedBytes { get; private set; }

    /// <summary>Uploads <paramref name="mesh"/> and its levels of detail into the pool. When the pool cannot hold it (one buffer at maxBufferSize), logs it and returns a mesh that is never drawn.</summary>
    public StreamedMesh CreateMesh(Mesh mesh)
    {
        var ranges = new MeshRange[1 + mesh.Lods.Count];
        try
        {
            foreach (var (level, lod) in mesh.Levels().Index())
                ranges[level] = _scene.Pool.Add(lod);
        }
        catch (MeshPoolFullException error)
        {
            _log.WriteLine($"stream: {error.Message}; the mesh is not drawn");
            foreach (var range in ranges)
                Free(range);
            Array.Clear(ranges);
        }
        var created = new StreamedMesh(this, ranges, mesh.CullMin, mesh.CullMax);
        Upload(created.Bytes);
        return created;
    }

    public StreamedTexture CreateTexture(TextureImage image)
    {
        var created = new StreamedTexture(this, SceneResources.Upload(_gpu, image), image.Mips.Sum(mip => (long)mip.Length));
        Upload(created.Bytes);
        return created;
    }

    /// <summary>Bindings of material <paramref name="index"/> of the scene; textures that are null (none, or not loaded yet) are plain white or flat.</summary>
    public StreamedMaterial CreateMaterial(int index, StreamedTexture? baseColor, StreamedTexture? normal, StreamedTexture? occlusion)
    {
        var material = _scene.Scene.Materials[index];
        var group = GpuHelpers.CreateBindGroup(_gpu, $"streamed.material.{material.Name}", _scene.Draws.MaterialLayout,
        [
            GpuHelpers.TextureEntry(0, View(baseColor, SceneResources.DefaultTexture.White)),
            GpuHelpers.TextureEntry(1, View(normal, SceneResources.DefaultTexture.FlatNormal)),
            GpuHelpers.TextureEntry(2, View(occlusion, SceneResources.DefaultTexture.WhiteLinear)),
            GpuHelpers.SamplerEntry(3, _scene.MaterialSampler),
        ]);
        return new StreamedMaterial(this, index, (nint)group, !material.Emissive && material.CastsShadows);
    }

    /// <param name="materials">Scene material index of every batch material.</param>
    /// <param name="min">World bounds of the batch.</param>
    /// <param name="max">World bounds of the batch.</param>
    public StreamedBatch CreateBatch(StreamedDraw[] draws, ReadOnlySpan<int> materials, Vector3 min, Vector3 max)
    {
        var count = (uint)draws.Sum(draw => draw.Mesh.Ranges.Length);
        var batchMaterials = 0;
        foreach (var draw in draws)
            batchMaterials = Math.Max(batchMaterials, draw.Material + 1);
        var sceneMaterials = new int[batchMaterials];
        for (var i = 0; i < batchMaterials; i++)
            sceneMaterials[i] = materials[i];
        var slots = _scene.Draws;
        var first = count > 0 ? slots.AllocateSlots(count) : 0u;
        var records = new GpuMeshInstance[count];
        var spheres = new Vector4[count];
        var runs = new List<StreamedRun>();
        var next = 0;
        for (var i = 0; i < draws.Length;)
        {
            var (mesh, material, _, _) = draws[i];
            var same = 1;
            while (i + same < draws.Length && ReferenceEquals(draws[i + same].Mesh, mesh) && draws[i + same].Material == material)
                same++;
            for (var level = 0; level < mesh.Ranges.Length; level++)
            {
                runs.Add(new StreamedRun(mesh, level, material, (uint)next, (uint)same));
                foreach (var draw in draws.AsSpan(i, same))
                {
                    records[next] = GpuMeshInstance.From(draw.World, draw.BaseColor, sceneMaterials[material]);
                    spheres[next++] = MeshCullMath.Sphere(mesh.CullMin, mesh.CullMax, draw.World);
                }
            }
            i += same;
        }
        if (count > 0)
            slots.WriteSlots(first, records, spheres);
        var bytes = (long)count * MeshDrawResources.SlotBytes;
        Upload(bytes);
        return new StreamedBatch(this, first, count, [.. runs], sceneMaterials, min, max, bytes);
    }

    /// <summary>
    /// Writes dressing cards into their place in the <see cref="Scene.DressingRoom"/>, still hidden. Counts as an upload, but
    /// not in <see cref="Bytes"/>: the room is there from the start.
    /// </summary>
    public StreamedCards CreateCards(CardRun[] runs)
    {
        var placed = new (int Group, GpuCullCell[] Cells)[runs.Length];
        for (var i = 0; i < runs.Length; i++)
        {
            var run = runs[i];
            var first = _gpuDriven.Layout.FirstGroup(run.Kind);
            _gpuDriven.WriteCards(first + run.FirstGroup, run.Cards);
            UploadedBytes += (long)run.Cards.Length * sizeof(GpuDrawInstance);
            placed[i] = (first + run.FirstGroup, [.. run.Cells.Select(cell => cell with { First = cell.First + (uint)(first * InstanceLayout.GroupSize) })]);
        }
        return new StreamedCards(_gpuDriven, placed);
    }

    /// <summary>Makes <paramref name="decals"/> the decals of the scene, at most as many as the <see cref="Scene.DressingRoom"/> holds. Counts like <see cref="CreateCards"/>.</summary>
    public void ShowDecals(List<Decal> decals)
    {
        var shown = _scene.Scene.Decals;
        shown.Clear();
        shown.AddRange(decals);
        _scene.WriteDecals();
        UploadedBytes += (long)decals.Count * sizeof(GpuDecal);
    }

    /// <summary>
    /// Writes a tile of the rain map (the scene has a <see cref="Scene.RainWindow"/>, which the caller tells afterwards).
    /// Counts as an upload, but not in <see cref="Bytes"/>: the texture is there from the start.
    /// </summary>
    public void WriteRainTile(int layer, int x, int z, ReadOnlySpan<byte> texels)
    {
        _rain.WriteTile(layer, x, z, texels);
        UploadedBytes += texels.Length;
    }

    /// <summary>The same for a tile of the moisture field (<see cref="Scene.MoistureWindow"/>).</summary>
    public void WriteMoistureTile((int X, int Y, int Z) tile, ReadOnlySpan<byte> texels)
    {
        _scene.WriteMoistureTile(tile, texels);
        UploadedBytes += texels.Length;
    }

    /// <summary>The same for a tile of the probes (<see cref="Scene.ProbeWindow"/>), see <see cref="ProbeResources.WriteTile"/>.</summary>
    public void WriteProbeTile((int X, int Y, int Z) tile, ReadOnlySpan<byte> sh, ReadOnlySpan<byte> aux)
    {
        _scene.Probes.WriteTile(tile, sh, aux);
        _realtime?.TakeProbes(tile, aux);
        UploadedBytes += sh.Length + aux.Length;
    }

    /// <summary>The same for the voxels of a tile of the <see cref="Scene.GiWindow"/>, joined for its place.</summary>
    public void WriteVoxelTile((int X, int Y, int Z) tile, VoxelTop top)
    {
        if (_realtime != null)
            UploadedBytes += _realtime.TakeVoxels(tile, top);
    }

    /// <summary>Moves an instance of the fixed part of the scene, see <see cref="SceneResources.SetInstanceTransform"/>.</summary>
    public void MoveInstance(int index, Matrix4x4 world, bool isJump) => _scene.SetInstanceTransform(index, world, isJump);

    /// <summary><see cref="Visible"/> or a visible batch's materials changed: the run table is rebuilt before the next frame.</summary>
    internal void MarkVisibleChanged() => _scene.Draws.MarkRunsChanged();

    internal void Update(CameraPose camera)
    {
        UploadedBytes = 0;
        _scene.Scene.Streamed!.Update(this, camera);
    }

    internal void Count(long bytes) => Bytes += bytes;

    internal void Free(MeshRange range) => _scene.Pool.Free(range);

    internal void FreeSlots(uint first, uint count)
    {
        if (count > 0)
            _scene.Draws.FreeSlots(first, count);
    }

    public void Dispose()
    {
        _scene.Scene.Streamed!.Release(this);
        Visible.Clear();
        _scene.Draws.MarkRunsChanged();
    }

    private void Upload(long bytes)
    {
        Count(bytes);
        UploadedBytes += bytes;
    }

    private WGPUTextureViewImpl* View(StreamedTexture? texture, SceneResources.DefaultTexture fallback) => texture == null ? _scene.TextureView(-1, fallback) : texture.Texture.View;
}
