using System.Text;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// 2D texture (optionally an array and/or with mips) or 3D texture (<see cref="Create3D"/>) with a view over the whole
/// resource. Array textures get a 2DArray view even with one layer, plus one 2D view per layer (mip 0) for use as render
/// attachments. 3D textures get one 3D view (sampling and storage binding alike). Multisampled ones (<c>samples</c> 4) can
/// only be drawn to, resolved and read per sample.
/// </summary>
public sealed unsafe class GpuTexture : IDisposable
{
    private readonly nint[] _layerViews;

    public GpuTexture(GpuDevice gpu, string label, int width, int height, WGPUTextureFormat format, ulong usage, int layers = 1, int mipLevels = 1, bool isArray = false, int samples = 1)
        : this(gpu, label, width, height, format, usage, layers, mipLevels, isArray, false, samples)
    {
    }

    private GpuTexture(GpuDevice gpu, string label, int width, int height, WGPUTextureFormat format, ulong usage, int layers, int mipLevels, bool isArray, bool is3D, int samples = 1)
    {
        Width = width;
        Height = height;
        Format = format;
        Layers = layers;
        MipLevels = mipLevels;
        IsArray = isArray;
        Is3D = is3D;
        var dimension = WGPUTextureDimension._2D;
        if (is3D)
            dimension = WGPUTextureDimension._3D;
        var labelBytes = Encoding.UTF8.GetBytes(label);
        fixed (byte* labelPtr = labelBytes)
        {
            var descriptor = new WGPUTextureDescriptor
            {
                label = new WGPUStringView { data = (sbyte*)labelPtr, length = (nuint)labelBytes.Length },
                usage = usage,
                dimension = dimension,
                size = new WGPUExtent3D { width = (uint)width, height = (uint)height, depthOrArrayLayers = (uint)layers },
                format = format,
                mipLevelCount = (uint)mipLevels,
                sampleCount = (uint)samples,
            };
            Texture = WGPU.DeviceCreateTexture(gpu.Device, &descriptor);
        }
        _layerViews = new nint[isArray ? layers : 0];
        if (!isArray)
        {
            View = WGPU.TextureCreateView(Texture, null);
            return;
        }
        View = CreateView(WGPUTextureViewDimension._2DArray, 0, (uint)layers, (uint)mipLevels);
        for (var i = 0; i < layers; i++)
            _layerViews[i] = (nint)CreateView(WGPUTextureViewDimension._2D, (uint)i, 1, 1);
    }

    /// <summary>3D texture of <paramref name="width"/> x <paramref name="height"/> x <paramref name="depth"/> texels, one mip.</summary>
    public static GpuTexture Create3D(GpuDevice gpu, string label, int width, int height, int depth, WGPUTextureFormat format, ulong usage)
    {
        return new GpuTexture(gpu, label, width, height, format, usage, depth, 1, false, true);
    }

    public WGPUTextureImpl* Texture { get; private set; }

    public WGPUTextureViewImpl* View { get; private set; }

    public int Width { get; }

    public int Height { get; }

    public WGPUTextureFormat Format { get; }

    /// <summary>Array layers, or the depth of a 3D texture.</summary>
    public int Layers { get; }

    public int Depth => Layers;

    public bool Is3D { get; }

    public int MipLevels { get; }

    public bool IsArray { get; }

    /// <summary>2D view of one array layer at mip 0 (array textures only).</summary>
    public WGPUTextureViewImpl* LayerView(int layer) => (WGPUTextureViewImpl*)_layerViews[layer];

    /// <summary>Uploads tightly packed texels of one mip level of one layer.</summary>
    public void Upload(GpuDevice gpu, int mip, int layer, ReadOnlySpan<byte> texels, int width, int height, int bytesPerTexel = 4) => Upload(gpu, mip, new WGPUOrigin3D { z = (uint)layer }, texels, width, height, bytesPerTexel);

    /// <summary>Uploads tightly packed texels to a rectangle of one layer (mip 0).</summary>
    public void UploadRegion(GpuDevice gpu, int layer, int x, int y, ReadOnlySpan<byte> texels, int width, int height, int bytesPerTexel) => Upload(gpu, 0, new WGPUOrigin3D { x = (uint)x, y = (uint)y, z = (uint)layer }, texels, width, height, bytesPerTexel);

    private void Upload(GpuDevice gpu, int mip, WGPUOrigin3D origin, ReadOnlySpan<byte> texels, int width, int height, int bytesPerTexel)
    {
        var destination = new WGPUTexelCopyTextureInfo { texture = Texture, mipLevel = (uint)mip, origin = origin, aspect = WGPUTextureAspect.All };
        var layout = new WGPUTexelCopyBufferLayout { bytesPerRow = (uint)(width * bytesPerTexel), rowsPerImage = (uint)height };
        var size = new WGPUExtent3D { width = (uint)width, height = (uint)height, depthOrArrayLayers = 1 };
        fixed (byte* data = texels)
            WGPU.QueueWriteTexture(gpu.Queue, &destination, data, (nuint)texels.Length, &layout, &size);
    }

    /// <summary>Uploads all texels of a 3D texture (tightly packed, x fastest, then y, then z).</summary>
    public void Upload3D(GpuDevice gpu, ReadOnlySpan<byte> texels, int bytesPerTexel) => Upload3D(gpu, default, texels, Width, Height, Depth, bytesPerTexel);

    /// <summary>Uploads a cube of <paramref name="edge"/> texels into a 3D texture.</summary>
    public void UploadBox(GpuDevice gpu, int x, int y, int z, ReadOnlySpan<byte> texels, int edge, int bytesPerTexel) => Upload3D(gpu, new WGPUOrigin3D { x = (uint)x, y = (uint)y, z = (uint)z }, texels, edge, edge, edge, bytesPerTexel);

    private void Upload3D(GpuDevice gpu, WGPUOrigin3D origin, ReadOnlySpan<byte> texels, int width, int height, int depth, int bytesPerTexel)
    {
        var destination = new WGPUTexelCopyTextureInfo { texture = Texture, mipLevel = 0, origin = origin, aspect = WGPUTextureAspect.All };
        var layout = new WGPUTexelCopyBufferLayout { bytesPerRow = (uint)(width * bytesPerTexel), rowsPerImage = (uint)height };
        var size = new WGPUExtent3D { width = (uint)width, height = (uint)height, depthOrArrayLayers = (uint)depth };
        fixed (byte* data = texels)
            WGPU.QueueWriteTexture(gpu.Queue, &destination, data, (nuint)texels.Length, &layout, &size);
    }

    private WGPUTextureViewImpl* CreateView(WGPUTextureViewDimension dimension, uint baseLayer, uint layerCount, uint mipCount)
    {
        var descriptor = new WGPUTextureViewDescriptor
        {
            format = Format,
            dimension = dimension,
            baseMipLevel = 0,
            mipLevelCount = mipCount,
            baseArrayLayer = baseLayer,
            arrayLayerCount = layerCount,
            aspect = WGPUTextureAspect.All,
        };
        return WGPU.TextureCreateView(Texture, &descriptor);
    }

    public void Dispose()
    {
        for (var i = 0; i < _layerViews.Length; i++)
        {
            if (_layerViews[i] != 0)
                WGPU.TextureViewRelease((WGPUTextureViewImpl*)_layerViews[i]);
            _layerViews[i] = 0;
        }
        if (View != null)
            WGPU.TextureViewRelease(View);
        if (Texture != null)
        {
            WGPU.TextureDestroy(Texture);
            WGPU.TextureRelease(Texture);
        }
        View = null;
        Texture = null;
    }
}
