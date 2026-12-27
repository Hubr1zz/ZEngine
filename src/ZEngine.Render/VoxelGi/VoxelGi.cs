using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>A light of the voxel shaders (GiLight in voxel_gi_common.wgsl), reduced as in <see cref="ProbeBaker"/>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GiLight
{
    public Vector3 Position;
    public LightType Kind;
    public Vector3 Direction;
    public float Luminous;
    public float Range;
    public float InnerCos;
    public float OuterCos;
    public float CullDistanceSquared;
    /// <summary>Which of the lights with a bounce row this is, <see cref="VoxelGi.NoRow"/> for the others.</summary>
    public uint RowSlot;
    public float ShareOpen;
    public float ShareClosed;

    /// <summary><see cref="Baked"/>, <see cref="Now"/> in a streamed world; <see cref="Sky"/> in a scene.</summary>
    public uint State;

    public const uint Baked = 1;
    public const uint Now = 2;
    /// <summary>Its bounce light goes into the sky grids (<see cref="Light.FollowsSky"/>).</summary>
    public const uint Sky = 4;
}

/// <summary>GiObject in voxel_gi_common.wgsl: a <see cref="GiObject"/> where it is now.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GiObjectPlace
{
    public Vector3 Position;
    public float VoxelSize;
    public Quaternion Rotation;
    public Vector3 Origin;
    public float Strength;
    public Vector3 Center;
    public float Radius;
}

/// <summary>vec3u of a uniform block.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct UInt3(uint X, uint Y, uint Z);

/// <summary>vec3i of a uniform block.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct Int3(int X, int Y, int Z);

/// <summary>vec4u of a uniform block.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct UInt4(uint X, uint Y, uint Z, uint W);

/// <summary>GiUniforms in voxel_gi_common.wgsl.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GiUniforms
{
    [InlineArray(Scene.MaxLights)]
    public struct LightArray
    {
        private GiLight _first;
    }

    [InlineArray(VoxelGi.MaxBeams)]
    public struct BeamArray
    {
        private GiLight _first;
    }

    [InlineArray(VoxelGi.MaxObjects)]
    public struct ObjectArray
    {
        private GiObjectPlace _first;
    }

    [InlineArray(VoxelGi.RowSlots)]
    public struct SlotRows
    {
        private uint _first;
    }

    public Vector3 VoxelOrigin;
    public float VoxelSize;
    public UInt3 Tops;
    public uint BlockOffset;
    public Vector3 ProbeOrigin;
    public float ProbeSpacing;
    public UInt3 ProbeDims;
    public uint TopOffset;
    public Vector4 CookieY;
    public float CookiePeriod;
    public uint HasTwoStates;
    public int MainLight;
    public uint LightCount;
    public float MissRadiance;
    public uint Rays;
    public uint ProbeCount;
    public float SkyRadiance;
    public uint FarCount;
    public uint IsDelta;
    public uint ObjectCount;
    public float BakedClosed;
    public SlotRows Rows;
    public UInt3 TopShift;
    public float BakedSky;
    public UInt3 ProbeShift;
    private uint _pad3;
    public Int3 ProbeFirst;
    private uint _pad4;
    public Int3 PictureLow;
    private uint _pad5;
    public Int3 PictureHigh;
    private uint _pad6;
    public Vector3 KeptLow;
    private uint _pad7;
    public Vector3 KeptHigh;
    private uint _pad8;
    public Vector3 BeforeLow;
    private uint _pad9;
    public Vector3 BeforeHigh;
    private uint _pad10;
    public Vector3 NowLow;
    private uint _pad11;
    public Vector3 NowHigh;
    private uint _pad12;
    public Vector3 BeamLow;
    public uint BeamCount;
    public Vector3 BeamHigh;
    public float BeamScale;
    public float FogDensity;
    public float FogHeightDensity;
    public float FogHeightBase;
    public float FogHeightFalloff;
    public ObjectArray Objects;
    public LightArray Lights;
    public BeamArray Beams;
}

/// <summary>
/// Lights a probe grid on the GPU (D22, real-time probes) in four steps: the rays of the probes find what they hit in the
/// sparse voxels of the scene (<see cref="VoxelScene"/>, probe_trace.wgsl), kept until geometry changes; the surfels of the
/// voxels get the light they give off (voxel_light.wgsl); the probes gather it (probe_gather.wgsl); and are smoothed like
/// the bake (probe_smooth.wgsl). Of a graded grid only the baked probes are traced, the others interpolated
/// (probe_expand.wgsl). What only depends on the geometry (validity, walls, AO) comes from the baked
/// <see cref="ProbeVolume"/>. Rays, lights, reflectance and units are those of <see cref="ProbeBaker"/>, so a full
/// update gives the picture of a bake up to the size of a voxel. Beams of lamps in the fog light the probes too, which a
/// bake does not know (VoxelGi.Beams.cs). For a streamed world it holds the
/// <see cref="GiWindow"/> (VoxelGi.Window.cs, driven by <see cref="StreamedProbes"/>).
/// </summary>
public sealed unsafe partial class VoxelGi : IDisposable
{
    public const uint NoRow = uint.MaxValue;

    /// <summary>Lights with a bounce row that count towards the secondary row, in the order of the scene.</summary>
    public const int RowSlots = 8;

    /// <summary>Grids of coefficients in the probe buffers (ALL_OPEN ... FIRST_SKY); <see cref="_raw"/> has one more for the rows.</summary>
    private const int States = 6;

    /// <summary>RAYS of probe_trace.wgsl.</summary>
    private const int RaysPerInvocation = 8;

    /// <summary>Grids of a finished result: open, closed, sky, rows.</summary>
    private const int ResultGrids = 4;

    private const int GroupSize = 64;

    /// <summary>Dispatches of one <see cref="Submit"/>; each has its own place in the job buffer (dynamic offset).</summary>
    public const int MaxWorks = 256;
    private const int JobStride = 256;

    private readonly GpuDevice _gpu;
    private readonly ProbeVolume? _volume;
    private readonly VoxelScene? _voxels;
    private readonly ProbeResources? _target;

    /// <summary>Places in a probe grid, and in the lists of traced and of interpolated probes.</summary>
    private readonly int _count;
    private readonly int _probes;
    private readonly int _interpolated;
    private readonly GpuSpanTimer? _timer;
    private readonly byte[] _jobData = new byte[JobStride * MaxWorks];
    private GiUniforms _lit;
    private WGPUBufferImpl* _uniforms;
    private WGPUBufferImpl* _jobs;
    private WGPUBufferImpl* _occupancy;
    private WGPUBufferImpl* _voxelRecords;
    private WGPUBufferImpl* _surfels;
    private WGPUBufferImpl* _surfelLight;
    private WGPUBufferImpl* _probeInfo;
    private WGPUBufferImpl* _probeList;
    private WGPUBufferImpl* _farTriangles;
    private WGPUBufferImpl* _hits;
    private WGPUBufferImpl* _met;
    private WGPUBufferImpl* _raw;
    private WGPUBufferImpl* _smooth;
    private WGPUBufferImpl* _temp;
    private WGPUBufferImpl* _aux;
    private readonly nint[] _results = new nint[2];
    private readonly nint[] _layouts = new nint[_files.Length];
    private readonly nint[] _pipelineLayouts = new nint[_files.Length];
    private readonly nint[] _shaders = new nint[_files.Length];
    private readonly nint[] _pipelines = new nint[_files.Length];

    /// <summary>
    /// One per stage up to the first axis of the smoothing, its other two axes, expanding the raw and the smoothed probes,
    /// then showing each of the two results after the other (0 without textures to write), forgetting hits and what they meet
    /// (0 without a window), the light in the air and what the probes see of it.
    /// </summary>
    private readonly nint[] _groups = new nint[14];

    /// <summary>Which of the two results is the current one.</summary>
    private int _current;

    public enum Stage
    {
        Trace,
        Light,
        Gather,
        Smooth,
        Expand,
        Resolve,

        /// <summary>Instead of <see cref="Resolve"/> in a streamed world.</summary>
        Delta,
        Forget,

        /// <summary>Which rays meet a <see cref="GiObject"/>, for all rounds of an update.</summary>
        Meet,

        /// <summary>The light of the <see cref="Beams"/> in the air of the bricks, for all rounds of an update.</summary>
        Beams,

        /// <summary>What every probe sees of that light, also for all rounds.</summary>
        Fog,
    }

    /// <summary>By <see cref="Stage"/>.</summary>
    private static readonly string[] _files = ["probe_trace.wgsl", "voxel_light_scene.wgsl", "probe_gather.wgsl", "probe_smooth.wgsl", "probe_expand.wgsl", "probe_resolve.wgsl", "probe_delta.wgsl", "probe_forget.wgsl", "probe_meet.wgsl", "voxel_beams.wgsl", "probe_beams.wgsl"];

    /// <summary>One dispatch: items [First, First + Count) of a stage.</summary>
    /// <param name="Mode">What the stage does with them (GiDispatch in voxel_gi_common.wgsl).</param>
    public readonly record struct Work(Stage Stage, int Group, int First, int Count, uint Mode);

    /// <param name="rays">Rays per probe; fewer when what they hit does not fit one buffer.</param>
    /// <param name="target">Textures <see cref="Show"/> writes, made for <paramref name="volume"/> (<see cref="ProbeResources.Upload"/> with isWritable); null = <see cref="Read"/> only.</param>
    /// <param name="isTimed">Fill <see cref="Milliseconds"/>; blocks after every dispatch of <see cref="TraceAll"/> and <see cref="UpdateAll"/>.</param>
    public VoxelGi(GpuDevice gpu, VoxelScene voxels, ProbeVolume volume, int rays, TextWriter? log = null, ProbeResources? target = null, bool isTimed = false)
    {
        var grid = (ulong)volume.Count * 16;
        if (grid * (States + 1) > gpu.MaxStorageBindingSize)
            throw new ArgumentException($"gi: {volume.DimX}x{volume.DimY}x{volume.DimZ} probes need {grid * (States + 1) >> 20} MiB in one buffer, the GPU binds {gpu.MaxStorageBindingSize >> 20} MiB; raise probe.spacing");
        _gpu = gpu;
        _log = log ?? TextWriter.Null;
        _volume = volume;
        _voxels = voxels;
        _target = target;
        _count = volume.Count;
        var list = CreateProbeList(volume, out _probes);
        _interpolated = list.Length - _probes * 3;
        Rays = (int)Math.Min(rays, VoxelScene.MaxBufferBytes / 4 / Math.Max(_probes, 1));
        if (Rays < rays)
            log?.WriteLine($"gi: {_probes} probes x {rays} rays do not fit {VoxelScene.MaxBufferBytes >> 20} MiB; using {Rays} rays");
        const ulong storage = WGPU.WGPUBufferUsage_Storage;
        _uniforms = gpu.CreateBuffer("gi.uniforms", (ulong)sizeof(GiUniforms), WGPU.WGPUBufferUsage_Uniform);
        _jobs = gpu.CreateBuffer("gi.jobs", JobStride * MaxWorks, WGPU.WGPUBufferUsage_Uniform);
        _occupancy = gpu.CreateBuffer<uint>("gi.occupancy", voxels.Occupancy, storage);
        _voxelRecords = gpu.CreateBuffer<uint>("gi.voxels", voxels.Voxels, storage);
        _surfels = gpu.CreateBuffer<VoxelSurfel>("gi.surfels", voxels.Surfels, storage);
        _surfelLight = gpu.CreateBuffer("gi.surfel_light", (ulong)Math.Max(voxels.Surfels.LongLength, 1) * 16, storage);
        _probeInfo = gpu.CreateBuffer<uint>("gi.probe_info", CreateProbeInfo(volume), storage);
        _probeList = gpu.CreateBuffer<uint>("gi.probe_list", list, storage);
        _farTriangles = gpu.CreateBuffer("gi.far_triangles", (ulong)Math.Max(voxels.FarTriangles.Length, 1) * (ulong)sizeof(FarTriangle), storage);
        gpu.Write<FarTriangle>(_farTriangles, 0, voxels.FarTriangles);
        _hits = gpu.CreateBuffer("gi.hits", (ulong)Math.Max(_probes, 1) * (ulong)Rays * 4, storage);
        _raw = gpu.CreateBuffer("gi.probes_raw", grid * (States + 1), storage | WGPU.WGPUBufferUsage_CopySrc);
        _smooth = gpu.CreateBuffer("gi.probes", grid * (States + 1), storage | WGPU.WGPUBufferUsage_CopySrc);
        _temp = gpu.CreateBuffer("gi.probes_temp", grid * (States + 1), storage);
        for (var i = 0; i < 2; i++)
            _results[i] = (nint)gpu.CreateBuffer("gi.result", grid * ResultGrids, storage | WGPU.WGPUBufferUsage_CopySrc);
        _aux = gpu.CreateBuffer<uint>("gi.probe_aux", CreateAux(volume), storage);
        CreateAir(16, 16);
        VideoBytes += (long)(voxels.Occupancy.Length + voxels.Voxels.Length + volume.Count + list.Length) * 4 + (long)_probes * Rays * 4 + voxels.Surfels.LongLength * 32 + (long)grid * ((States + 1) * 3 + ResultGrids * 2) + volume.Count * 4L;
        CreatePipelines();
        if (isTimed && gpu.HasTimestamps)
            _timer = new GpuSpanTimer(gpu, ["trace", "light", "gather", "smooth", "expand"]);
    }

    /// <summary>The voxels of a single scene.</summary>
    public VoxelScene Voxels => _voxels ?? throw new InvalidOperationException("the voxels of a streamed world come in tiles");

    /// <summary>Bytes of all buffers.</summary>
    public long VideoBytes { get; private set; }

    /// <summary>Probes that are traced: valid, and baked in a graded grid.</summary>
    public int ProbeCount => _probes;

    /// <summary>Rays per probe.</summary>
    public int Rays { get; }

    /// <summary>GPU milliseconds of the last <see cref="TraceAll"/> and <see cref="UpdateAll"/>; smooth includes expanding.</summary>
    public (double Trace, double Light, double Gather, double Smooth) Milliseconds { get; private set; }

    /// <summary>Voxelizes the triangles that the bake of <paramref name="scene"/> traces.</summary>
    public static VoxelScene Voxelize(Scene scene, RenderSettings settings, float size, TextWriter? log = null) => VoxelScene.Build(TriangleBvh.Triangles(scene), Materials(scene, settings), ProbeBaker.ProbeBounds(scene), size, log);

    /// <summary>What the materials of a scene do with light, as in <see cref="ProbeBaker"/>.</summary>
    public static VoxelMaterial[] Materials(Scene scene, RenderSettings settings)
    {
        var materials = new VoxelMaterial[scene.Materials.Count];
        for (var i = 0; i < materials.Length; i++)
        {
            var material = scene.Materials[i];
            var emission = ColorMath.Luminance(material.EmissiveColor ?? material.AverageColor);
            materials[i] = new VoxelMaterial(MathF.Min(ColorMath.Luminance(material.AverageColor) * settings.ProbeAlbedoScale, ProbeBaker.MaxAlbedo), 0f, false);
            if (material.Emissive)
                materials[i] = material.EmissiveKind == EmissiveKind.Sky ? new VoxelMaterial(0f, emission, true) : new VoxelMaterial(emission * settings.ProbeSkyRadiance, 0f, true);
        }
        return materials;
    }

    private static uint[] CreateProbeInfo(ProbeVolume volume)
    {
        var info = new uint[volume.Count];
        for (var i = 0; i < info.Length; i++)
        {
            if (volume.IsValid(i))
                info[i] = volume.Walls[i] & 0x3FFFFFFF | 1u << 31;
        }
        return info;
    }

    /// <summary>AO and the validity byte of the aux texture per probe.</summary>
    private static uint[] CreateAux(ProbeVolume volume)
    {
        var aux = new uint[volume.Count];
        for (var i = 0; i < aux.Length; i++)
            aux[i] = volume.Aux[i * ProbeVolume.AuxBytes] | (uint)ProbeResources.Validity(volume, i) << 8;
        return aux;
    }

    /// <summary>3 words per traced probe (rotation of its rays, index), then 1 word per interpolated one (index | level &lt;&lt; 30).</summary>
    private static uint[] CreateProbeList(ProbeVolume volume, out int traced)
    {
        var list = new List<uint>();
        var interpolated = new List<uint>();
        Span<uint> words = stackalloc uint[3];
        for (var i = 0; i < volume.Count; i++)
        {
            if (!volume.IsValid(i))
                continue;
            if (volume.Bricks != null && !volume.Bricks.IsBaked(i))
            {
                interpolated.Add((uint)i | (uint)volume.Bricks.Level(i) << 30);
                continue;
            }
            var rotation = volume.Bricks == null ? ProbeBaker.ProbeRotation(i) : ProbeBaker.ProbeRotation(volume.Position(i), volume.Spacing);
            PackProbe(rotation, i, words);
            list.AddRange(words);
        }
        traced = list.Count / 3;
        return [.. list, .. interpolated];
    }

    /// <summary>A traced probe in the probe list: the rotation of its rays, its index.</summary>
    internal static void PackProbe(Quaternion rotation, int index, Span<uint> words)
    {
        words[0] = Snorm(rotation.X) | Snorm(rotation.Y) << 16;
        words[1] = Snorm(rotation.Z) | Snorm(rotation.W) << 16;
        words[2] = (uint)index;

        static uint Snorm(float value) => (ushort)(short)MathF.Round(value * 32767f);
    }

    private void CreatePipelines()
    {
        for (var i = 0; i < _files.Length; i++)
        {
            if (_window == null ? (Stage)i is Stage.Delta or Stage.Forget or Stage.Meet : (Stage)i == Stage.Resolve)
                continue;
            var (reads, writes) = Bindings((Stage)i);
            var entries = new List<WGPUBindGroupLayoutEntry> { GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Compute, WGPUBufferBindingType.Uniform), GpuHelpers.BufferLayout(1, WGPU.WGPUShaderStage_Compute, WGPUBufferBindingType.Uniform, true) };
            foreach (var binding in reads)
                entries.Add(GpuHelpers.BufferLayout(binding, WGPU.WGPUShaderStage_Compute, WGPUBufferBindingType.ReadOnlyStorage));
            if ((Stage)i is Stage.Resolve or Stage.Delta)
            {
                entries.Add(GpuHelpers.StorageTextureLayout(14, WGPU.WGPUShaderStage_Compute, ProbeResources.ShFormat, WGPUTextureViewDimension._3D));
                entries.Add(GpuHelpers.StorageTextureLayout(15, WGPU.WGPUShaderStage_Compute, ProbeResources.AuxFormat, WGPUTextureViewDimension._3D));
                if ((Stage)i == Stage.Delta)
                {
                    entries.Add(GpuHelpers.Texture3DLayout(16, WGPU.WGPUShaderStage_Compute, WGPUTextureSampleType.UnfilterableFloat));
                    entries.Add(GpuHelpers.Texture3DLayout(17, WGPU.WGPUShaderStage_Compute, WGPUTextureSampleType.UnfilterableFloat));
                }
            }
            else
            {
                entries.Add(GpuHelpers.BufferLayout(writes, WGPU.WGPUShaderStage_Compute, WGPUBufferBindingType.Storage));
            }
            if (ReadsBake((Stage)i))
                entries.Add(GpuHelpers.Texture3DLayout(16, WGPU.WGPUShaderStage_Compute, WGPUTextureSampleType.UnfilterableFloat));
            var layout = GpuHelpers.CreateBindGroupLayout(_gpu, _files[i], CollectionsMarshal.AsSpan(entries));
            var pipelineLayout = GpuHelpers.CreatePipelineLayout(_gpu, _files[i], [(nint)layout]);
            var shader = _gpu.CreateShader(_files[i], Source((Stage)i));
            (_layouts[i], _pipelineLayouts[i], _shaders[i]) = ((nint)layout, (nint)pipelineLayout, (nint)shader);
            _pipelines[i] = (nint)GpuHelpers.CreateComputePipeline(_gpu, _files[i], pipelineLayout, shader);
        }
        CreateGroups();
    }

    private string Source(Stage stage)
    {
        string[] files = (stage, _window != null) switch
        {
            (Stage.Light, false) => ["voxel_light.wgsl", "voxel_light_scene.wgsl"],
            (Stage.Light, true) => ["voxel_objects.wgsl", "voxel_light.wgsl", "voxel_light_window.wgsl"],
            (Stage.Meet, _) => ["voxel_objects.wgsl", "probe_meet.wgsl"],
            (Stage.Gather, true) => ["voxel_objects.wgsl", "probe_gather_window.wgsl"],
            (Stage.Beams, false) => ["voxel_beams_scene.wgsl", "voxel_beams.wgsl"],
            (Stage.Beams, true) => ["voxel_objects.wgsl", "voxel_beams_window.wgsl", "voxel_beams.wgsl"],
            (Stage.Fog, false) => ["probe_beams_scene.wgsl", "probe_beams.wgsl"],
            (Stage.Fog, true) => ["voxel_objects.wgsl", "probe_beams_window.wgsl", "probe_beams.wgsl"],
            _ => [_files[(int)stage]],
        };
        return string.Concat(files.Prepend("voxel_gi_common.wgsl").Select(ShaderLibrary.Load));
    }

    /// <summary>The stage reads the baked probes of the picture too.</summary>
    private bool ReadsBake(Stage stage) => _window != null && stage == Stage.Gather;

    private void CreateGroups()
    {
        // Light reads the smoothed probes, gather writes the raw ones; the three smoothing passes end in _smooth.
        _groups[0] = CreateGroup(Stage.Trace, null, null);
        _groups[1] = CreateGroup(Stage.Light, _smooth, null);
        _groups[2] = CreateGroup(Stage.Gather, null, _raw);
        _groups[3] = CreateGroup(Stage.Smooth, _raw, _smooth);
        _groups[4] = CreateGroup(Stage.Smooth, _smooth, _temp);
        _groups[5] = CreateGroup(Stage.Smooth, _temp, _smooth);
        _groups[6] = CreateGroup(Stage.Expand, null, _raw);
        _groups[7] = CreateGroup(Stage.Expand, null, _smooth);
        _groups[12] = CreateGroup(Stage.Beams, null, null);
        _groups[13] = CreateGroup(Stage.Fog, null, null);
        if (_window != null)
        {
            _groups[10] = CreateGroup(Stage.Forget, null, null);
            _groups[11] = CreateGroup(Stage.Meet, null, null);
            CreateDeltaGroups(_target!);
            return;
        }
        if (_target == null)
            return;
        for (var i = 0; i < 2; i++)
        {
            _groups[8 + i] = (nint)GpuHelpers.CreateBindGroup(_gpu, "gi", (WGPUBindGroupLayoutImpl*)_layouts[(int)Stage.Resolve],
            [
                GpuHelpers.BufferEntry(0, _uniforms, (ulong)sizeof(GiUniforms)),
                GpuHelpers.BufferEntry(1, _jobs, 16),
                GpuHelpers.BufferEntry(8, (WGPUBufferImpl*)_results[1 - i], WGPU.WGPU_WHOLE_SIZE),
                GpuHelpers.BufferEntry(12, (WGPUBufferImpl*)_results[i], WGPU.WGPU_WHOLE_SIZE),
                GpuHelpers.BufferEntry(13, _aux, WGPU.WGPU_WHOLE_SIZE),
                GpuHelpers.TextureEntry(14, _target.Sh.View),
                GpuHelpers.TextureEntry(15, _target.Aux.View),
            ]);
        }
    }

    /// <summary>Storage bindings of a stage (the numbers in the shaders).</summary>
    private (uint[] Reads, uint Writes) Bindings(Stage stage) => stage switch
    {
        Stage.Gather when _window != null => ([4, 5, 7, 11, 17, 19], 9),
        Stage.Meet => ([2, 3, 4, 7, 11], 17),
        Stage.Trace => ([2, 3, 4, 7, 10], 11),
        Stage.Light => ([2, 3, 4, 6, 8], 5),
        Stage.Gather => ([4, 5, 7, 10, 11, 19], 9),
        Stage.Beams => ([2, 3, 4], 18),
        Stage.Fog when _window != null => ([4, 7, 11, 17, 18], 19),
        Stage.Fog => ([4, 7, 11, 18], 19),
        Stage.Smooth => ([6, 8], 9),
        Stage.Expand => ([6, 7], 9),
        Stage.Forget => ([4, 7], 11),
        Stage.Delta => ([8, 12], 14),
        _ => ([8, 12, 13], 14),
    };

    private nint CreateGroup(Stage stage, WGPUBufferImpl* probesIn, WGPUBufferImpl* probesOut)
    {
        ReadOnlySpan<nint> buffers = [0, 0, (nint)_occupancy, (nint)_voxelRecords, (nint)_surfels, (nint)_surfelLight, (nint)_probeInfo, (nint)_probeList, (nint)probesIn, (nint)probesOut, (nint)_farTriangles, (nint)_hits, 0, 0, 0, 0, 0, (nint)_met, (nint)_air, (nint)_airSeen];
        var (reads, writes) = Bindings(stage);
        var entries = new List<WGPUBindGroupEntry> { GpuHelpers.BufferEntry(0, _uniforms, (ulong)sizeof(GiUniforms)), GpuHelpers.BufferEntry(1, _jobs, 16) };
        foreach (var binding in reads)
            entries.Add(GpuHelpers.BufferEntry(binding, (WGPUBufferImpl*)buffers[(int)binding], WGPU.WGPU_WHOLE_SIZE));
        entries.Add(GpuHelpers.BufferEntry(writes, (WGPUBufferImpl*)buffers[(int)writes], WGPU.WGPU_WHOLE_SIZE));
        if (ReadsBake(stage))
            entries.Add(GpuHelpers.TextureEntry(16, _target!.BakedSh!.View));
        return (nint)GpuHelpers.CreateBindGroup(_gpu, "gi", (WGPUBindGroupLayoutImpl*)_layouts[(int)stage], CollectionsMarshal.AsSpan(entries));
    }

    /// <summary>Takes the lights and settings for the next update; false when they are those of the last one.</summary>
    /// <param name="fog">What the beams light; without it they give nothing.</param>
    public bool Prepare(Scene scene, RenderSettings settings, in GiFog fog = default)
    {
        var volume = _volume!;
        var uniforms = new GiUniforms
        {
            VoxelOrigin = Voxels.Origin,
            VoxelSize = Voxels.Size,
            Tops = new UInt3((uint)Voxels.Tops.X, (uint)Voxels.Tops.Y, (uint)Voxels.Tops.Z),
            BlockOffset = (uint)Voxels.BlockOffset,
            TopOffset = (uint)Voxels.TopOffset,
            ProbeOrigin = volume.Origin,
            ProbeSpacing = volume.Spacing,
            ProbeDims = new UInt3((uint)volume.DimX, (uint)volume.DimY, (uint)volume.DimZ),
            ProbeCount = (uint)_count,
            Rays = (uint)Rays,
            FarCount = (uint)Voxels.FarTriangles.Length,
            MissRadiance = ColorMath.Luminance(settings.ClearColor),
            SkyRadiance = settings.ProbeSkyRadiance,
            LightCount = (uint)Math.Min(scene.Lights.Count, Scene.MaxLights),
        };
        uniforms.MainLight = ShadowSetup.FindMainLight(scene.Lights, (int)uniforms.LightCount);
        if (uniforms.MainLight >= 0)
        {
            var rotation = ShadowSetup.LightRotation(Vector3.Normalize(scene.Lights[uniforms.MainLight].Direction));
            uniforms.CookieY = new Vector4(rotation.M12, rotation.M22, rotation.M32, rotation.M42) * (Cookies.Size / settings.CookieWorldSize);
            uniforms.CookiePeriod = settings.CookieLouverPeriod;
            uniforms.HasTwoStates = settings.ProbeSunApart ? 1u : 0u;
        }
        var brightest = 0f;
        for (var i = 0; i < uniforms.LightCount; i++)
            brightest = MathF.Max(brightest, ProbeBaker.Luminous(scene.Lights[i]));
        var slots = 0u;
        for (var i = 0; i < uniforms.LightCount; i++)
        {
            var light = scene.Lights[i];
            // Gives the probes nothing, so its changes must not start an update; it keeps its place for MainLight.
            if (light.IsGlow)
            {
                uniforms.Lights[i] = new GiLight { RowSlot = NoRow };
                continue;
            }
            var slot = NoRow;
            if (slots < RowSlots && light.BounceRow.Length > 0 && scene.PaletteOpen.FindRow(light.BounceRow) is { } row)
            {
                uniforms.Rows[(int)slots] = (uint)row.Index;
                slot = slots++;
            }
            uniforms.Lights[i] = Reduce(light, brightest, slot);
            if (light.FollowsSky && i != uniforms.MainLight && settings.ProbeSkyRadiance > 0f)
                uniforms.Lights[i].State = GiLight.Sky;
        }
        TakeBeams(ref uniforms, scene.Lights, fog);
        return Take(uniforms);
    }

    private static GiLight Reduce(in Light light, float brightest, uint slot)
    {
        var cull = float.MaxValue;
        if (light.Type != LightType.Directional && light.Range <= 0f && brightest > 0f)
            cull = ProbeBaker.Luminous(light) / (ProbeBaker.CullShare * brightest);
        return new GiLight
        {
            Position = light.Position,
            Kind = light.Type,
            Direction = Vector3.Normalize(light.Direction),
            Luminous = ProbeBaker.Luminous(light),
            Range = light.Range,
            InnerCos = MathF.Cos(light.InnerConeAngle),
            OuterCos = MathF.Cos(light.OuterConeAngle),
            CullDistanceSquared = cull,
            RowSlot = slot,
        };
    }

    private bool Take(in GiUniforms uniforms)
    {
        if (MemoryMarshal.AsBytes(new ReadOnlySpan<GiUniforms>(in uniforms)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<GiUniforms>(in _lit))))
            return false;
        _lit = uniforms;
        _gpu.Write(_uniforms, uniforms);
        return true;
    }

    /// <summary>Finds what the rays of all probes hit; needed once, and again when geometry changed.</summary>
    public void TraceAll()
    {
        Milliseconds = default;
        Run(new Work(Stage.Trace, 0, 0, _probes, 0));
    }

    /// <summary>The stages of an update that gives the result of a bake with <paramref name="bounces"/> bounces (<see cref="RenderSettings.ProbeBounces"/>), each over all of its items.</summary>
    public Work[] Plan(int bounces)
    {
        var plan = new List<Work>();
        PlanBeams(_probes, plan);
        Plan(bounces, [(0, Voxels.Surfels.Length, 0)], _probes, plan);
        return [.. plan];
    }

    /// <param name="surfels">Ranges and what is added to the mode of their light.</param>
    private void Plan(int bounces, List<(int First, int Count, uint Mode)> surfels, int traced, List<Work> plan)
    {
        // The round with mode k reads the probes of the round before: their first bounce gives exactly the second one.
        for (var round = 0; round < Math.Max(bounces, 1); round++)
        {
            foreach (var (first, count, mode) in surfels)
                Add(new Work(Stage.Light, 1, first, count, (uint)Math.Min(round, 2) + mode));
            PlanGather(traced, 0, plan);
        }

        void Add(in Work work)
        {
            if (work.Count > 0)
                plan.Add(work);
        }
    }

    private void PlanGather(int traced, uint mode, List<Work> plan)
    {
        if (traced > 0)
            plan.Add(new Work(Stage.Gather, 2, 0, traced, mode));
        // As ProbeBaker.Denoise: the interpolated probes take part in the smoothing, then follow from the others again.
        if (_interpolated > 0)
            plan.Add(new Work(Stage.Expand, 6, 0, _interpolated, (uint)_probes * 3));
        for (var axis = 0; axis < 3; axis++)
            plan.Add(new Work(Stage.Smooth, 3 + axis, 0, _count, (uint)axis));
        if (_interpolated > 0)
            plan.Add(new Work(Stage.Expand, 7, 0, _interpolated, (uint)_probes * 3));
    }

    /// <summary>Runs a whole <see cref="Plan"/> now and makes it the current result.</summary>
    public void UpdateAll(ReadOnlySpan<Work> plan)
    {
        Milliseconds = (Milliseconds.Trace, 0, 0, 0);
        foreach (var work in plan)
            Run(work);
        Publish();
    }

    private int Invocations(in Work work)
    {
        // A workgroup per probe.
        if (work.Stage == Stage.Fog)
            return work.Count * GroupSize;
        if (work.Stage is not (Stage.Trace or Stage.Meet))
            return work.Count;
        return work.Count * ((Rays + RaysPerInvocation - 1) / RaysPerInvocation);
    }

    /// <summary>Items of one dispatch at most: long ones would hit the driver's time limit and block the picture.</summary>
    private int LargestWork(Stage stage) => stage switch
    {
        Stage.Trace or Stage.Meet => Math.Max((1 << 20) / Rays, GroupSize),
        Stage.Light or Stage.Beams => 1 << 18,
        Stage.Gather => Math.Max((1 << 22) / Rays, GroupSize),
        Stage.Fog => 1 << 14,
        _ => 1 << 20,
    };

    private void Run(in Work work)
    {
        var chunk = LargestWork(work.Stage);
        for (var done = 0; done < work.Count; done += chunk)
        {
            Submit([work with { First = work.First + done, Count = Math.Min(chunk, work.Count - done) }]);
            if (_timer == null)
                continue;
            _timer.Read();
            var ms = _timer.Milliseconds;
            Milliseconds = (Milliseconds.Trace + ms[0], Milliseconds.Light + ms[1], Milliseconds.Gather + ms[2], Milliseconds.Smooth + ms[3] + ms[4]);
        }
    }

    /// <summary>Runs up to <see cref="MaxWorks"/> dispatches, one after the other, before anything submitted later.</summary>
    /// <param name="timer">Timer whose span 0 measures them; null = the own one, by the stage of the first.</param>
    public void Submit(ReadOnlySpan<Work> works, GpuSpanTimer? timer = null)
    {
        if (works.IsEmpty)
            return;
        for (var i = 0; i < works.Length; i++)
            MemoryMarshal.Write(_jobData.AsSpan(i * JobStride), new UInt4((uint)works[i].First, (uint)works[i].Count, works[i].Mode, 0));
        _gpu.Write<byte>(_jobs, 0, _jobData.AsSpan(0, works.Length * JobStride));
        var span = timer == null ? (int)works[0].Stage : 0;
        timer ??= _timer;
        WGPUPassTimestampWrites* timestamps = null;
        if (timer != null && span < timer.Names.Count)
            timestamps = timer.Writes(span);
        var encoder = WGPU.DeviceCreateCommandEncoder(_gpu.Device, null);
        var pass = GpuHelpers.BeginComputePass(encoder, "gi"u8, timestamps);
        for (var i = 0; i < works.Length; i++)
        {
            var offset = (uint)(i * JobStride);
            WGPU.ComputePassEncoderSetPipeline(pass, (WGPUComputePipelineImpl*)_pipelines[(int)works[i].Stage]);
            WGPU.ComputePassEncoderSetBindGroup(pass, 0, (WGPUBindGroupImpl*)_groups[works[i].Group], 1, &offset);
            WGPU.ComputePassEncoderDispatchWorkgroups(pass, GpuHelpers.Groups(Invocations(works[i]), GroupSize), 1, 1);
        }
        GpuHelpers.EndComputePass(pass);
        timer?.Resolve(encoder);
        Finish(encoder);
    }

    private void Finish(WGPUCommandEncoderImpl* encoder)
    {
        var commands = WGPU.CommandEncoderFinish(encoder, null);
        WGPU.CommandEncoderRelease(encoder);
        WGPU.QueueSubmit(_gpu.Queue, 1, &commands);
        WGPU.CommandBufferRelease(commands);
    }

    /// <summary>Makes the probes of the finished plan the current result; the one before stays for <see cref="Show"/> to blend from.</summary>
    public void Publish()
    {
        _current = 1 - _current;
        var grid = (ulong)_count * 16;
        var encoder = WGPU.DeviceCreateCommandEncoder(_gpu.Device, null);
        WGPU.CommandEncoderCopyBufferToBuffer(encoder, _smooth, 0, (WGPUBufferImpl*)_results[_current], 0, grid * 3);
        WGPU.CommandEncoderCopyBufferToBuffer(encoder, _raw, grid * States, (WGPUBufferImpl*)_results[_current], grid * 3, grid);
        Finish(encoder);
    }

    /// <summary>The dispatch that writes the target textures: the previous result blended with <paramref name="share"/> of the current one.</summary>
    public Work Show(float share) => new(_window == null ? Stage.Resolve : Stage.Delta, 8 + _current, 0, _count, BitConverter.SingleToUInt32Bits(share));

    /// <summary>Reads the probes back: a volume with the geometry of the baked one and the light of the current result.</summary>
    public ProbeVolume Read()
    {
        var baked = _volume!;
        var volume = new ProbeVolume(baked.Origin, baked.Spacing, baked.DimX, baked.DimY, baked.DimZ, baked.Bricks);
        if (baked.HasTwoStates)
            volume.SplitStates();
        baked.Aux.CopyTo(volume.Aux, 0);
        baked.Walls.CopyTo(volume.Walls, 0);
        var grid = volume.Count * ProbeVolume.Coefficients;
        var light = Download((WGPUBufferImpl*)_results[_current], grid * ResultGrids);
        light.AsSpan(0, grid).CopyTo(volume.ShOpen);
        if (volume.HasTwoStates)
            light.AsSpan(grid, grid).CopyTo(volume.ShClosed);
        light.AsSpan(grid * 2, grid).CopyTo(volume.Sky);
        var rows = light.AsSpan(grid * 3);
        for (var i = 0; i < volume.Count; i++)
        {
            var share = (byte)MathF.Round(rows[i * 4 + 1] * 255f);
            volume.Aux[i * ProbeVolume.AuxBytes + 2] = (byte)rows[i * 4];
            volume.Aux[i * ProbeVolume.AuxBytes + 3] = share;
        }
        return volume;
    }

    private float[] Download(WGPUBufferImpl* buffer, int count)
    {
        var bytes = (ulong)count * sizeof(float);
        var target = _gpu.CreateBuffer("gi.read", bytes, WGPU.WGPUBufferUsage_MapRead);
        try
        {
            var encoder = WGPU.DeviceCreateCommandEncoder(_gpu.Device, null);
            WGPU.CommandEncoderCopyBufferToBuffer(encoder, buffer, 0, target, 0, bytes);
            var commands = WGPU.CommandEncoderFinish(encoder, null);
            WGPU.CommandEncoderRelease(encoder);
            WGPU.QueueSubmit(_gpu.Queue, 1, &commands);
            WGPU.CommandBufferRelease(commands);
            if (!WgpuUtil.MapReadSync(_gpu.Instance, _gpu.Device, target, 0, (nuint)bytes, out var message))
                throw new InvalidOperationException($"probe map failed: {message}");
            var values = new ReadOnlySpan<float>(WGPU.BufferGetConstMappedRange(target, 0, (nuint)bytes), count).ToArray();
            WGPU.BufferUnmap(target);
            return values;
        }
        finally
        {
            WGPU.BufferRelease(target);
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        ReleaseGroups();
        foreach (var pipeline in _pipelines.Where(pipeline => pipeline != 0))
            WGPU.ComputePipelineRelease((WGPUComputePipelineImpl*)pipeline);
        foreach (var shader in _shaders.Where(shader => shader != 0))
            WGPU.ShaderModuleRelease((WGPUShaderModuleImpl*)shader);
        foreach (var layout in _pipelineLayouts.Where(layout => layout != 0))
            WGPU.PipelineLayoutRelease((WGPUPipelineLayoutImpl*)layout);
        foreach (var layout in _layouts.Where(layout => layout != 0))
            WGPU.BindGroupLayoutRelease((WGPUBindGroupLayoutImpl*)layout);
        ReadOnlySpan<nint> buffers = [(nint)_uniforms, (nint)_jobs, (nint)_occupancy, (nint)_voxelRecords, (nint)_surfels, (nint)_surfelLight, (nint)_probeInfo, (nint)_probeList, (nint)_farTriangles, (nint)_hits, (nint)_met, (nint)_air, (nint)_airSeen, (nint)_raw, (nint)_smooth, (nint)_temp, (nint)_aux, _results[0], _results[1]];
        foreach (var buffer in buffers)
        {
            if (buffer != 0)
                WGPU.BufferRelease((WGPUBufferImpl*)buffer);
        }
    }

    private void ReleaseGroups()
    {
        for (var i = 0; i < _groups.Length; i++)
        {
            if (_groups[i] != 0)
                WGPU.BindGroupRelease((WGPUBindGroupImpl*)_groups[i]);
            _groups[i] = 0;
        }
    }
}
