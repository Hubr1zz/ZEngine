using System.Runtime.InteropServices;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Named GPU spans from timestamp queries (S5; the P1 "per-pass GPU timing" item for the passes that use it): span k
/// owns queries 2k (begin) and 2k + 1 (end), written through pass descriptors like <see cref="GpuTimer"/>. A span may
/// cover several passes (begin on the first, end on the last). Results land in a preallocated array, so reading
/// allocates nothing. Read synchronously after the frame (bench use only).
/// </summary>
public sealed unsafe class GpuSpanTimer : IDisposable
{
    private const ulong ResolveStride = 256;

    private readonly GpuDevice _gpu;
    private readonly float _periodNs;
    private readonly double[] _ms;
    private readonly uint _count;
    private WGPUQuerySetImpl* _querySet;
    private WGPUBufferImpl* _resolveBuffer;
    private WGPUBufferImpl* _readBuffer;
    private WGPUPassTimestampWrites* _writes;
    private ulong _written;

    public GpuSpanTimer(GpuDevice gpu, IReadOnlyList<string> names)
    {
        if (names.Count > 32)
            throw new ArgumentException("at most 32 spans", nameof(names));
        _gpu = gpu;
        Names = names;
        _ms = new double[names.Count];
        _count = (uint)names.Count * 2;
        var descriptor = new WGPUQuerySetDescriptor { label = WgpuUtil.Str("spans"u8), type = WGPUQueryType.Timestamp, count = _count };
        _querySet = WGPU.DeviceCreateQuerySet(gpu.Device, &descriptor);
        _resolveBuffer = gpu.CreateBuffer("spans.resolve", _count * ResolveStride, WGPU.WGPUBufferUsage_QueryResolve | WGPU.WGPUBufferUsage_CopySrc);
        _readBuffer = gpu.CreateBuffer("spans.read", _count * sizeof(ulong), WGPU.WGPUBufferUsage_MapRead);
        _periodNs = WGPU.QueueGetTimestampPeriod(gpu.Queue);
        _writes = (WGPUPassTimestampWrites*)NativeMemory.AllocZeroed((nuint)sizeof(WGPUPassTimestampWrites));
    }

    public IReadOnlyList<string> Names { get; }

    /// <summary>Milliseconds per span of the last <see cref="Read"/> (0 = not written that frame).</summary>
    public ReadOnlySpan<double> Milliseconds => _ms;

    /// <summary>Timestamp writes for a pass that begins and/or ends <paramref name="span"/>; null when neither.</summary>
    public WGPUPassTimestampWrites* Writes(int span, bool begin = true, bool end = true)
    {
        if (!begin && !end)
            return null;
        var beginIndex = begin ? (uint)span * 2 : WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED;
        var endIndex = end ? (uint)span * 2 + 1 : WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED;
        *_writes = new WGPUPassTimestampWrites { querySet = _querySet, beginningOfPassWriteIndex = beginIndex, endOfPassWriteIndex = endIndex };
        if (begin)
            _written |= 1UL << (span * 2);
        if (end)
            _written |= 1UL << (span * 2 + 1);
        return _writes;
    }

    /// <summary>Resolves the queries written since the last call (never an unwritten one, see <see cref="GpuTimer.Resolve"/>).</summary>
    public void Resolve(WGPUCommandEncoderImpl* encoder)
    {
        WGPU.CommandEncoderClearBuffer(encoder, _readBuffer, 0, _count * sizeof(ulong));
        for (var index = 0u; index < _count; index++)
        {
            if ((_written & (1UL << (int)index)) == 0)
                continue;
            WGPU.CommandEncoderResolveQuerySet(encoder, _querySet, index, 1, _resolveBuffer, index * ResolveStride);
            WGPU.CommandEncoderCopyBufferToBuffer(encoder, _resolveBuffer, index * ResolveStride, _readBuffer, index * sizeof(ulong), sizeof(ulong));
        }
        _written = 0;
    }

    /// <summary>Blocks until the resolved values are readable and fills <see cref="Milliseconds"/>.</summary>
    public void Read()
    {
        var bytes = (nuint)(_count * sizeof(ulong));
        if (!WgpuUtil.MapReadSync(_gpu.Instance, _gpu.Device, _readBuffer, 0, bytes, out var message))
            throw new InvalidOperationException($"span timestamp map failed: {message}");
        try
        {
            var values = (ulong*)WGPU.BufferGetConstMappedRange(_readBuffer, 0, bytes);
            for (var span = 0; span < _ms.Length; span++)
            {
                var begin = values[span * 2];
                var end = values[span * 2 + 1];
                _ms[span] = end <= begin ? 0 : (end - begin) * (double)_periodNs / 1e6;
            }
        }
        finally
        {
            WGPU.BufferUnmap(_readBuffer);
        }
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
