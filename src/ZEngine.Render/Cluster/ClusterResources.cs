using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>WGSL <c>Cluster</c> (cluster.wgsl, 32 bytes, uniform).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct ClusterUniforms
{
    /// <summary>dot((world, 1), this) = view depth in metres in front of the camera.</summary>
    public Vector4 ViewRow;
    public float Near;
    /// <summary><see cref="ClusterGrid.SliceScale"/>.</summary>
    public float Scale;
    /// <summary>0 = cluster.enabled off: the shaders walk every light and every decal (the comparison path).</summary>
    public uint Enabled;
    public uint DecalCount;
}

/// <summary>
/// GPU side of the <see cref="ClusterGrid"/>: its uniform, cell table and item list, rebuilt and uploaded once per frame
/// (<see cref="Update"/>) and bound by the passes whose light loop walks it (lighting, fog, forward objects, the grass
/// sheet) and by the decal pass (decals). The particle simulation has no storage buffer slot left for it.
/// </summary>
public sealed unsafe class ClusterResources : IDisposable
{
    private readonly GpuDevice _gpu;
    private readonly ClusterGrid _grid = new();
    private ClusterSphere[] _lights = new ClusterSphere[Scene.MaxLights];
    private ClusterSphere[] _decals = [];

    public ClusterResources(GpuDevice gpu)
    {
        _gpu = gpu;
        UniformBuffer = gpu.CreateBuffer("cluster.uniforms", (ulong)sizeof(ClusterUniforms), WGPU.WGPUBufferUsage_Uniform | WGPU.WGPUBufferUsage_CopyDst);
        CellBuffer = gpu.CreateBuffer("cluster.cells", CellBufferSize, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopyDst);
        ItemBuffer = gpu.CreateBuffer("cluster.items", ItemBufferSize, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopyDst);
    }

    public WGPUBufferImpl* UniformBuffer { get; }

    public WGPUBufferImpl* CellBuffer { get; }

    public WGPUBufferImpl* ItemBuffer { get; }

    public ulong CellBufferSize => ClusterGrid.CellCount * 2 * sizeof(uint);

    public ulong ItemBufferSize => ClusterGrid.MaxItems * sizeof(uint);

    public ClusterGrid Grid => _grid;

    /// <summary>CPU time of the last <see cref="Update"/> (build and upload).</summary>
    public double LastBuildMs { get; private set; }

    /// <summary>
    /// Bounding sphere of a light: the farther of its range and its range in the fog (light.vol_range, which the froxels
    /// use instead) around its position; directional or unlimited lights reach everywhere.
    /// </summary>
    public static ClusterSphere LightSphere(in GpuLight light) => light.Kind == 0 || light.Range <= 0f ? new ClusterSphere(light.Position, 0f) : new ClusterSphere(light.Position, MathF.Max(light.Range, light.VolRange));

    /// <summary>Layout of the bindings <c>cluster</c>, <c>cluster_cells</c> and <c>cluster_items</c> of cluster.wgsl at <paramref name="first"/> and the two after it.</summary>
    public static WGPUBindGroupLayoutEntry[] LayoutEntries(uint first, ulong visibility) =>
    [
        GpuHelpers.BufferLayout(first, visibility, WGPUBufferBindingType.Uniform),
        GpuHelpers.BufferLayout(first + 1, visibility, WGPUBufferBindingType.ReadOnlyStorage),
        GpuHelpers.BufferLayout(first + 2, visibility, WGPUBufferBindingType.ReadOnlyStorage),
    ];

    /// <summary>The buffers for <see cref="LayoutEntries"/>.</summary>
    public WGPUBindGroupEntry[] Entries(uint first) =>
    [
        GpuHelpers.BufferEntry(first, UniformBuffer, (ulong)sizeof(ClusterUniforms)),
        GpuHelpers.BufferEntry(first + 1, CellBuffer, CellBufferSize),
        GpuHelpers.BufferEntry(first + 2, ItemBuffer, ItemBufferSize),
    ];

    /// <summary>Bounding sphere of a decal box: its center and half its diagonal.</summary>
    public static ClusterSphere DecalSphere(in Decal decal)
    {
        var world = decal.World;
        var diagonal = new Vector3(new Vector3(world.M11, world.M12, world.M13).Length(), new Vector3(world.M21, world.M22, world.M23).Length(), new Vector3(world.M31, world.M32, world.M33).Length());
        return new ClusterSphere(world.Translation, diagonal.Length() * 0.5f);
    }

    /// <summary>Builds the grid of this frame from the unjittered camera and uploads it.</summary>
    public void Update(RenderSettings settings, Matrix4x4 view, Matrix4x4 projection, Vector2 viewport, ReadOnlySpan<GpuLight> lights, IReadOnlyList<Decal> decals, int mainLight)
    {
        var start = Stopwatch.GetTimestamp();
        var near = settings.ClusterNear;
        var far = settings.ClusterFar;
        if (_decals.Length < decals.Count)
            _decals = new ClusterSphere[decals.Count];
        for (var i = 0; i < lights.Length; i++)
            _lights[i] = LightSphere(lights[i]);
        for (var i = 0; i < decals.Count; i++)
            _decals[i] = DecalSphere(decals[i]);
        _gpu.Write(UniformBuffer, new ClusterUniforms
        {
            ViewRow = -new Vector4(view.M13, view.M23, view.M33, view.M43),
            Near = near,
            Scale = ClusterGrid.SliceScale(near, far),
            Enabled = settings.ClusterEnabled ? 1u : 0u,
            DecalCount = (uint)decals.Count,
        });
        if (settings.ClusterEnabled)
        {
            _grid.Build(view, projection, near, far, viewport, _lights.AsSpan(0, lights.Length), _decals.AsSpan(0, decals.Count), mainLight);
            _gpu.Write<uint>(CellBuffer, 0, _grid.Cells);
            if (_grid.ItemCount > 0)
                _gpu.Write<uint>(ItemBuffer, 0, _grid.Items.AsSpan(0, _grid.ItemCount));
        }
        LastBuildMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    public void Dispose()
    {
        WGPU.BufferRelease(UniformBuffer);
        WGPU.BufferRelease(CellBuffer);
        WGPU.BufferRelease(ItemBuffer);
    }
}
