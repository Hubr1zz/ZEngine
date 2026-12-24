using System.Globalization;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Where one mesh lives in the <see cref="MeshPool"/>: draws use base vertex <see cref="BaseVertex"/> with the mesh's
/// own local indices starting at <see cref="FirstIndex"/>. <see cref="IsEmpty"/> = not in the pool (nothing to draw).
/// </summary>
public readonly record struct MeshRange(uint BaseVertex, uint FirstIndex, uint IndexCount, uint VertexCount)
{
    public bool IsEmpty => IndexCount == 0;
}

/// <summary>Thrown when a mesh, or a whole scene, does not fit even into a pool buffer of the device's maxBufferSize.</summary>
public sealed class MeshPoolFullException(string message) : InvalidOperationException(message);

/// <summary>
/// Geometry pool of the mesh draws: every mesh's vertices in one vertex buffer (<see cref="Mesh.Stride"/> bytes per
/// vertex) and its indices in one u32 index buffer, each with a <see cref="RangeAllocator"/> (units: vertices,
/// indices). A full buffer doubles: a new buffer gets the old contents by a GPU copy submitted at once, and
/// <see cref="Generation"/> counts up (the passes read the buffer pointers every frame, so nothing else is rebuilt).
/// One buffer never exceeds the device's maxBufferSize; what would need more throws <see cref="MeshPoolFullException"/>
/// before wgpu sees it: a whole scene in <see cref="Require"/>, a single mesh in <see cref="Add"/>.
/// </summary>
public sealed unsafe class MeshPool : IDisposable
{
    private readonly GpuDevice _gpu;
    private readonly RangeAllocator _vertices;
    private readonly RangeAllocator _indices;

    /// <summary>An empty pool with room for <paramref name="meshes"/>, or <see cref="MeshPoolFullException"/> when they need too large a buffer.</summary>
    /// <param name="spareVertices">Room for more before it grows (as much of it as one buffer may have).</param>
    /// <param name="spareIndices">The same for indices.</param>
    public MeshPool(GpuDevice gpu, IEnumerable<Mesh> meshes, uint spareVertices = 0, uint spareIndices = 0)
    {
        _gpu = gpu;
        var (vertices, indices) = Require(meshes, gpu.MaxBufferSize);
        var vertexCapacity = (uint)Math.Min((ulong)vertices + spareVertices, gpu.MaxBufferSize / Mesh.Stride);
        var indexCapacity = (uint)Math.Min((ulong)indices + spareIndices, gpu.MaxBufferSize / sizeof(uint));
        _vertices = new RangeAllocator(vertexCapacity);
        _indices = new RangeAllocator(indexCapacity);
        VertexBuffer = Create("mesh_pool.vertices", Bytes(vertexCapacity, Mesh.Stride), WGPU.WGPUBufferUsage_Vertex);
        IndexBuffer = Create("mesh_pool.indices", Bytes(indexCapacity, sizeof(uint)), WGPU.WGPUBufferUsage_Index);
    }

    /// <summary>
    /// Vertices and indices of all <paramref name="meshes"/> and their <see cref="Mesh.Lods"/> that <see cref="Add"/> uploads, each counted once. Throws
    /// <see cref="MeshPoolFullException"/> naming the largest ones when either need more than <paramref name="maxBufferSize"/>.
    /// </summary>
    public static (uint Vertices, uint Indices) Require(IEnumerable<Mesh> meshes, ulong maxBufferSize)
    {
        var uploaded = meshes.SelectMany(mesh => mesh.Levels()).Where(mesh => mesh.VertexCount > 0 && mesh.Indices.Length > 0).ToHashSet<Mesh>(ReferenceEqualityComparer.Instance);
        var vertices = uploaded.Sum(mesh => (long)mesh.VertexCount);
        var indices = uploaded.Sum(mesh => (long)mesh.Indices.Length);
        var excess = new List<string>();
        if ((ulong)vertices * Mesh.Stride > maxBufferSize)
            excess.Add(Excess(uploaded, "vertices", mesh => (long)mesh.VertexCount * Mesh.Stride));
        if ((ulong)indices * sizeof(uint) > maxBufferSize)
            excess.Add(Excess(uploaded, "indices", mesh => (long)mesh.Indices.Length * sizeof(uint)));
        if (excess.Count > 0)
            throw new MeshPoolFullException($"the meshes of the scene do not fit into one GPU buffer (at most {MiB((long)maxBufferSize)}): {string.Join("; ", excess)}");
        return ((uint)vertices, (uint)indices);
    }

    private static string Excess(IReadOnlyCollection<Mesh> meshes, string kind, Func<Mesh, long> bytes)
    {
        var largest = meshes.OrderByDescending(bytes).Take(3).Select(mesh => $"'{mesh.Name}' {MiB(bytes(mesh))}");
        return $"{MiB(meshes.Sum(bytes))} of {kind} in {meshes.Count} mesh(es), the largest {string.Join(", ", largest)}";
    }

    // Rounded up, so that a total just above the limit does not read like the limit.
    private static string MiB(long bytes) => string.Create(CultureInfo.InvariantCulture, $"{Math.Ceiling(bytes / 1048576.0 * 10.0) / 10.0:0.#} MiB");

    public WGPUBufferImpl* VertexBuffer { get; private set; }

    public WGPUBufferImpl* IndexBuffer { get; private set; }

    /// <summary>Size of <see cref="VertexBuffer"/> in bytes.</summary>
    public ulong VertexBytes => Bytes(_vertices.Capacity, Mesh.Stride);

    /// <summary>Size of <see cref="IndexBuffer"/> in bytes.</summary>
    public ulong IndexBytes => Bytes(_indices.Capacity, sizeof(uint));

    public uint VertexCapacity => _vertices.Capacity;

    public uint IndexCapacity => _indices.Capacity;

    public uint VerticesUsed => _vertices.Used;

    public uint IndicesUsed => _indices.Used;

    /// <summary>Counts up whenever a buffer was replaced by a larger one.</summary>
    public int Generation { get; private set; }

    /// <summary>Uploads <paramref name="mesh"/> (this level only) into free ranges, growing a buffer when needed.</summary>
    public MeshRange Add(Mesh mesh)
    {
        var vertexCount = (uint)mesh.VertexCount;
        var indexCount = (uint)mesh.Indices.Length;
        if (vertexCount == 0 || indexCount == 0)
            return default;
        var maxVertices = _gpu.MaxBufferSize / Mesh.Stride;
        var maxIndices = _gpu.MaxBufferSize / sizeof(uint);
        if (vertexCount > maxVertices || indexCount > maxIndices)
            throw new MeshPoolFullException($"mesh '{mesh.Name}' ({vertexCount} vertices, {indexCount} indices) is larger than one pool buffer may be ({_gpu.MaxBufferSize >> 20} MiB)");
        if (!_vertices.TryAllocate(vertexCount, out var baseVertex))
        {
            GrowVertices(vertexCount, maxVertices, mesh.Name);
            _vertices.TryAllocate(vertexCount, out baseVertex);
        }
        if (!_indices.TryAllocate(indexCount, out var firstIndex))
        {
            try
            {
                GrowIndices(indexCount, maxIndices, mesh.Name);
            }
            catch (MeshPoolFullException)
            {
                _vertices.Free(baseVertex, vertexCount);
                throw;
            }
            _indices.TryAllocate(indexCount, out firstIndex);
        }
        _gpu.Write<float>(VertexBuffer, (ulong)baseVertex * Mesh.Stride, mesh.Vertices);
        _gpu.Write<uint>(IndexBuffer, (ulong)firstIndex * sizeof(uint), mesh.Indices);
        return new MeshRange(baseVertex, firstIndex, indexCount, vertexCount);
    }

    /// <summary>Gives the ranges of <paramref name="range"/> back (its data stays until overwritten).</summary>
    public void Free(MeshRange range)
    {
        if (range.IsEmpty)
            return;
        _vertices.Free(range.BaseVertex, range.VertexCount);
        _indices.Free(range.FirstIndex, range.IndexCount);
    }

    private void GrowVertices(uint needed, ulong max, string name)
    {
        var capacity = NewCapacity(_vertices.Capacity, needed, max, name, "vertex", Mesh.Stride);
        VertexBuffer = Replace(VertexBuffer, "mesh_pool.vertices", VertexBytes, Bytes(capacity, Mesh.Stride), WGPU.WGPUBufferUsage_Vertex);
        _vertices.Grow(capacity);
        Generation++;
    }

    private void GrowIndices(uint needed, ulong max, string name)
    {
        var capacity = NewCapacity(_indices.Capacity, needed, max, name, "index", sizeof(uint));
        IndexBuffer = Replace(IndexBuffer, "mesh_pool.indices", IndexBytes, Bytes(capacity, sizeof(uint)), WGPU.WGPUBufferUsage_Index);
        _indices.Grow(capacity);
        Generation++;
    }

    /// <summary>Double the capacity, or more when one mesh needs it; never above <paramref name="max"/>.</summary>
    private static uint NewCapacity(uint current, uint needed, ulong max, string name, string kind, int stride)
    {
        var target = Math.Max((ulong)current * 2, (ulong)current + needed);
        target = Math.Min(target, max);
        if (target < (ulong)current + needed)
            throw new MeshPoolFullException($"mesh '{name}' does not fit into the {kind} pool: {current} in use, {needed} more needed, at most {max} in one {(max * (ulong)stride) >> 20} MiB buffer");
        return (uint)target;
    }

    private WGPUBufferImpl* Replace(WGPUBufferImpl* old, string label, ulong oldBytes, ulong newBytes, ulong usage)
    {
        var fresh = Create(label, newBytes, usage);
        var encoder = WGPU.DeviceCreateCommandEncoder(_gpu.Device, null);
        WGPU.CommandEncoderCopyBufferToBuffer(encoder, old, 0, fresh, 0, oldBytes);
        var commands = WGPU.CommandEncoderFinish(encoder, null);
        WGPU.CommandEncoderRelease(encoder);
        WGPU.QueueSubmit(_gpu.Queue, 1, &commands);
        WGPU.CommandBufferRelease(commands);
        WGPU.BufferRelease(old);
        return fresh;
    }

    private WGPUBufferImpl* Create(string label, ulong bytes, ulong usage) => _gpu.CreateBuffer(label, Math.Max(bytes, 16UL), usage | WGPU.WGPUBufferUsage_CopySrc);

    private static ulong Bytes(uint count, int stride) => Math.Max((ulong)count * (ulong)stride, 16UL);

    public void Dispose()
    {
        if (VertexBuffer != null)
            WGPU.BufferRelease(VertexBuffer);
        if (IndexBuffer != null)
            WGPU.BufferRelease(IndexBuffer);
        VertexBuffer = null;
        IndexBuffer = null;
    }
}
