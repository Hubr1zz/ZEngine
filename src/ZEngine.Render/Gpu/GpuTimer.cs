using System.Runtime.InteropServices;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// GPU durations of one frame from timestamp queries, in milliseconds. Main spans geometry..present and includes the
/// lighting, froxel, fog apply, taa and bloom passes, which are also timed on their own. Taa is the resolve + sharpen, or
/// the pass-through copy while TAA is off (<see cref="TaaActive"/>). <see cref="FroxelConverged"/> marks a
/// frame whose froxel time includes the froxel.converge_frames inject dispatches of a history reset (not a steady-state
/// cost; benches leave it out). <see cref="SsaoMs"/> is the D22 small-radius AO compute pass (0 while ao.strength = 0 and
/// contact shadows are off), <see cref="ContactMs"/> the contact shadow march before it (0 while shadow.contact.enabled = 0);
/// <see cref="ParticleMs"/> spans the D23 particle simulation compute pass and the particle draw, <see cref="ParticleSimMs"/> the former alone. <see cref="UiMs"/> is the game's UI
/// pass, drawn after present and not part of Main (0 while no menu is open). <see cref="PresentMs"/> is the present pass
/// (bloom add, vignette, tone map, dither), <see cref="DecalMs"/> the decal pass.
/// </summary>
public readonly record struct GpuTimings(double ShadowMs, double MainMs, double LightingMs, double FroxelMs, double FogApplyMs, double TaaMs, double BloomMs, bool FroxelConverged = false, bool TaaActive = false, double SsaoMs = 0, double ParticleMs = 0, double UiMs = 0, double PresentMs = 0, double DecalMs = 0, double ContactMs = 0, double ParticleSimMs = 0)
{
    /// <summary>The particle draw: <see cref="ParticleMs"/> without the simulation.</summary>
    public double ParticleDrawMs => ParticleMs - ParticleSimMs;
}

/// <summary>
/// Timestamp queries written at pass boundaries (WebGPU core <c>timestampWrites</c>, feature TimestampQuery):
/// 0/1 = start of the first / end of the last shadow pass, 2/3 = start of the geometry pass / end of the present pass,
/// 4/5 lighting pass, 6/7 froxel compute pass (inject dispatches + integrate), 8/9 fog apply pass, 10/11 start of bloom
/// down level 0 / end of bloom up level 0, 12/13 start of the taa resolve (or copy) / end of the taa sharpen (or copy),
/// 14/15 the small-radius AO compute pass, 16/17 the particle simulation, 25 the end of the particle draw, 18/19 the game's UI pass,
/// 20 start of the present pass (it ends at 3), 21/22 the decal pass, 23/24 the contact shadow compute pass.
/// <see cref="Writes"/> serves render and compute pass descriptors alike (both
/// take <see cref="WGPUPassTimestampWrites"/>; see <see cref="GpuHelpers.BeginComputePass"/>). Read synchronously after
/// the frame (bench use only).
/// </summary>
public sealed unsafe class GpuTimer : IDisposable
{
    public const uint ShadowBegin = 0;
    public const uint ShadowEnd = 1;
    public const uint MainBegin = 2;
    public const uint MainEnd = 3;
    public const uint LightingBegin = 4;
    public const uint LightingEnd = 5;
    public const uint FroxelBegin = 6;
    public const uint FroxelEnd = 7;
    public const uint FogApplyBegin = 8;
    public const uint FogApplyEnd = 9;
    public const uint BloomBegin = 10;
    public const uint BloomEnd = 11;
    public const uint TaaBegin = 12;
    public const uint TaaEnd = 13;
    public const uint SsaoBegin = 14;
    public const uint SsaoEnd = 15;
    public const uint ParticleBegin = 16;
    public const uint ParticleSimEnd = 17;
    public const uint UiBegin = 18;
    public const uint UiEnd = 19;
    public const uint PresentBegin = 20;
    public const uint DecalBegin = 21;
    public const uint DecalEnd = 22;
    public const uint ContactBegin = 23;
    public const uint ContactEnd = 24;
    public const uint ParticleEnd = 25;
    private const uint Count = 26;
    private const ulong Bytes = Count * sizeof(ulong);
    // Resolve destinations must be 256-byte aligned, so each query resolves into its own 256-byte slot.
    private const ulong ResolveStride = 256;

    private readonly GpuDevice _gpu;
    private readonly float _periodNs;
    private WGPUQuerySetImpl* _querySet;
    private WGPUBufferImpl* _resolveBuffer;
    private WGPUBufferImpl* _readBuffer;
    private WGPUPassTimestampWrites* _writes;
    // Queries written since the last Resolve, one bit per index.
    private uint _written;

    public GpuTimer(GpuDevice gpu)
    {
        _gpu = gpu;
        var descriptor = new WGPUQuerySetDescriptor { label = WgpuUtil.Str("timestamps"u8), type = WGPUQueryType.Timestamp, count = Count };
        _querySet = WGPU.DeviceCreateQuerySet(gpu.Device, &descriptor);
        _resolveBuffer = gpu.CreateBuffer("timestamps.resolve", Count * ResolveStride, WGPU.WGPUBufferUsage_QueryResolve | WGPU.WGPUBufferUsage_CopySrc);
        _readBuffer = gpu.CreateBuffer("timestamps.read", Bytes, WGPU.WGPUBufferUsage_MapRead);
        _periodNs = WGPU.QueueGetTimestampPeriod(gpu.Queue);
        _writes = (WGPUPassTimestampWrites*)NativeMemory.AllocZeroed((nuint)sizeof(WGPUPassTimestampWrites));
    }

    /// <summary>
    /// The two indices of a compute pass must be neighbours: wgpu-native resets every query from one to the other when the
    /// pass begins, also those other passes have written, and resolving such a query hangs the GPU (<see cref="Resolve"/>).
    /// Timestamp writes for a pass descriptor (<see cref="WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED"/> = no write); null when
    /// neither index is set (WebGPU rejects writes without any index). The pointer stays valid until the next call.
    /// </summary>
    public WGPUPassTimestampWrites* Writes(uint beginIndex, uint endIndex)
    {
        if (beginIndex == WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED && endIndex == WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED)
            return null;
        *_writes = new WGPUPassTimestampWrites { querySet = _querySet, beginningOfPassWriteIndex = beginIndex, endOfPassWriteIndex = endIndex };
        MarkWritten(beginIndex);
        MarkWritten(endIndex);
        return _writes;
    }

    private void MarkWritten(uint index)
    {
        if (index != WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED)
            _written |= 1u << (int)index;
    }

    /// <summary>
    /// Resolves only the queries written since the last call; the others read as 0. Resolving a query that was never
    /// written hangs the GPU with wgpu-native on Vulkan (NVIDIA): the driver watchdog resets it after ~2 s and devices
    /// with work in flight are lost.
    /// </summary>
    public void Resolve(WGPUCommandEncoderImpl* encoder)
    {
        WGPU.CommandEncoderClearBuffer(encoder, _readBuffer, 0, Bytes);
        for (var index = 0u; index < Count; index++)
        {
            if ((_written & (1u << (int)index)) == 0)
                continue;
            WGPU.CommandEncoderResolveQuerySet(encoder, _querySet, index, 1, _resolveBuffer, index * ResolveStride);
            WGPU.CommandEncoderCopyBufferToBuffer(encoder, _resolveBuffer, index * ResolveStride, _readBuffer, index * sizeof(ulong), sizeof(ulong));
        }
        _written = 0;
    }

    /// <summary>Blocks until the resolved values are readable. Unwritten queries read as 0 (e.g. no shadow pass ran).</summary>
    /// <param name="froxelConverged">Stored in <see cref="GpuTimings.FroxelConverged"/>.</param>
    /// <param name="taaActive">Stored in <see cref="GpuTimings.TaaActive"/>.</param>
    public GpuTimings Read(bool froxelConverged = false, bool taaActive = false)
    {
        if (!WgpuUtil.MapReadSync(_gpu.Instance, _gpu.Device, _readBuffer, 0, (nuint)Bytes, out var message))
            throw new InvalidOperationException($"timestamp map failed: {message}");
        try
        {
            var values = (ulong*)WGPU.BufferGetConstMappedRange(_readBuffer, 0, (nuint)Bytes);
            return new GpuTimings(ToMs(values[ShadowBegin], values[ShadowEnd]), ToMs(values[MainBegin], values[MainEnd]), ToMs(values[LightingBegin], values[LightingEnd]), ToMs(values[FroxelBegin], values[FroxelEnd]), ToMs(values[FogApplyBegin], values[FogApplyEnd]), ToMs(values[TaaBegin], values[TaaEnd]), ToMs(values[BloomBegin], values[BloomEnd]), froxelConverged, taaActive, ToMs(values[SsaoBegin], values[SsaoEnd]), ToMs(values[ParticleBegin], values[ParticleEnd]), ToMs(values[UiBegin], values[UiEnd]), ToMs(values[PresentBegin], values[MainEnd]), ToMs(values[DecalBegin], values[DecalEnd]), ToMs(values[ContactBegin], values[ContactEnd]), ToMs(values[ParticleBegin], values[ParticleSimEnd]));
        }
        finally
        {
            WGPU.BufferUnmap(_readBuffer);
        }
    }

    private double ToMs(ulong begin, ulong end)
    {
        if (end <= begin)
            return 0;
        return (end - begin) * (double)_periodNs / 1e6;
    }

    public void Dispose()
    {
        if (_writes != null)
            NativeMemory.Free(_writes);
        _writes = null;
        if (_readBuffer != null)
            WGPU.BufferRelease(_readBuffer);
        if (_resolveBuffer != null)
            WGPU.BufferRelease(_resolveBuffer);
        if (_querySet != null)
            WGPU.QuerySetRelease(_querySet);
        _readBuffer = null;
        _resolveBuffer = null;
        _querySet = null;
    }
}
