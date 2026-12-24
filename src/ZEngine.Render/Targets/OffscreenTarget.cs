using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>RGBA8Unorm texture target that can be read back to PNG.</summary>
public unsafe class OffscreenTarget : RenderTarget
{
    private readonly GpuDevice _gpu;
    private GpuTexture _texture;

    public OffscreenTarget(GpuDevice gpu, int width, int height)
    {
        _gpu = gpu;
        Format = WGPUTextureFormat.RGBA8Unorm;
        CanReadBack = true;
        _texture = Create(width, height);
    }

    public override void Resize(int width, int height)
    {
        if (width == Width && height == Height)
            return;
        _texture.Dispose();
        _texture = Create(width, height);
    }

    private GpuTexture Create(int width, int height)
    {
        Width = width;
        Height = height;
        return new GpuTexture(_gpu, "offscreen", width, height, Format, WGPU.WGPUTextureUsage_RenderAttachment | WGPU.WGPUTextureUsage_CopySrc);
    }

    public override bool Acquire()
    {
        CurrentTexture = _texture.Texture;
        CurrentView = _texture.View;
        return true;
    }

    public override void EndFrame()
    {
        CurrentTexture = null;
        CurrentView = null;
    }

    public override void Dispose() => _texture.Dispose();
}
