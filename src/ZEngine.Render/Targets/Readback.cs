using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>Copies a color texture into a mappable buffer (rows padded to 256 bytes) and returns tight RGBA8 pixels.</summary>
public sealed unsafe class Readback : IDisposable
{
    private readonly GpuDevice _gpu;
    private WGPUBufferImpl* _buffer;

    public Readback(GpuDevice gpu, int width, int height)
    {
        _gpu = gpu;
        Width = width;
        Height = height;
        PaddedRowBytes = (uint)((width * 4 + 255) & ~255);
        Pixels = new byte[width * height * 4];
        _buffer = gpu.CreateBuffer("readback", (ulong)PaddedRowBytes * (ulong)height, WGPU.WGPUBufferUsage_MapRead);
    }

    public int Width { get; }

    public int Height { get; }

    public uint PaddedRowBytes { get; }

    /// <summary>Last read pixels, tightly packed RGBA8, top row first.</summary>
    public byte[] Pixels { get; }

    public void EncodeCopy(WGPUCommandEncoderImpl* encoder, WGPUTextureImpl* texture)
    {
        var source = new WGPUTexelCopyTextureInfo { texture = texture, aspect = WGPUTextureAspect.All };
        var destination = new WGPUTexelCopyBufferInfo { buffer = _buffer, layout = new WGPUTexelCopyBufferLayout { bytesPerRow = PaddedRowBytes, rowsPerImage = (uint)Height } };
        var size = new WGPUExtent3D { width = (uint)Width, height = (uint)Height, depthOrArrayLayers = 1 };
        WGPU.CommandEncoderCopyTextureToBuffer(encoder, &source, &destination, &size);
    }

    /// <summary>Blocks until the copy submitted earlier is done, then fills <see cref="Pixels"/>. BGRA sources are swizzled.</summary>
    public void Read(bool sourceIsBgra)
    {
        var total = (nuint)(PaddedRowBytes * (uint)Height);
        if (!WgpuUtil.MapReadSync(_gpu.Instance, _gpu.Device, _buffer, 0, total, out var message))
            throw new InvalidOperationException($"readback map failed: {message}");
        try
        {
            var mapped = (byte*)WGPU.BufferGetConstMappedRange(_buffer, 0, total);
            var rowBytes = Width * 4;
            for (var y = 0; y < Height; y++)
                new ReadOnlySpan<byte>(mapped + y * PaddedRowBytes, rowBytes).CopyTo(Pixels.AsSpan(y * rowBytes, rowBytes));
        }
        finally
        {
            WGPU.BufferUnmap(_buffer);
        }
        if (!sourceIsBgra)
            return;
        for (var i = 0; i < Pixels.Length; i += 4)
            (Pixels[i], Pixels[i + 2]) = (Pixels[i + 2], Pixels[i]);
    }

    public void Dispose()
    {
        if (_buffer == null)
            return;
        WGPU.BufferRelease(_buffer);
        _buffer = null;
    }
}
