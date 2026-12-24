using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>Window swap chain. Prefers a non-sRGB 8-bit format because the present pass encodes sRGB itself.</summary>
public sealed unsafe class SurfaceTarget : RenderTarget
{
    private readonly GpuDevice _gpu;
    private readonly ulong _usage;
    private readonly WGPUPresentMode _presentMode;
    private readonly WGPUCompositeAlphaMode _alphaMode;

    public SurfaceTarget(GpuDevice gpu, int width, int height)
    {
        if (gpu.Surface == null)
            throw new InvalidOperationException("device was created without a surface");
        _gpu = gpu;
        WGPUSurfaceCapabilities capabilities;
        if (WGPU.SurfaceGetCapabilities(gpu.Surface, gpu.Adapter, &capabilities) != WGPUStatus.Success)
            throw new InvalidOperationException("wgpuSurfaceGetCapabilities failed");
        try
        {
            Format = PickFormat(capabilities);
            CanReadBack = (capabilities.usages & WGPU.WGPUTextureUsage_CopySrc) != 0;
            _usage = WGPU.WGPUTextureUsage_RenderAttachment;
            if (CanReadBack)
                _usage |= WGPU.WGPUTextureUsage_CopySrc;
            _presentMode = WGPUPresentMode.Fifo;
            _alphaMode = capabilities.alphaModeCount > 0 ? capabilities.alphaModes[0] : WGPUCompositeAlphaMode.Auto;
        }
        finally
        {
            WGPU.SurfaceCapabilitiesFreeMembers(capabilities);
        }
        Resize(width, height);
    }

    private static WGPUTextureFormat PickFormat(in WGPUSurfaceCapabilities capabilities)
    {
        for (nuint i = 0; i < capabilities.formatCount; i++)
        {
            var format = capabilities.formats[i];
            if (format == WGPUTextureFormat.BGRA8Unorm || format == WGPUTextureFormat.RGBA8Unorm)
                return format;
        }
        if (capabilities.formatCount == 0)
            throw new InvalidOperationException("surface reports no formats");
        return capabilities.formats[0];
    }

    public override void Resize(int width, int height)
    {
        Width = Math.Max(width, 1);
        Height = Math.Max(height, 1);
        var configuration = new WGPUSurfaceConfiguration
        {
            device = _gpu.Device,
            format = Format,
            usage = _usage,
            width = (uint)Width,
            height = (uint)Height,
            alphaMode = _alphaMode,
            presentMode = _presentMode,
        };
        WGPU.SurfaceConfigure(_gpu.Surface, &configuration);
    }

    public override bool Acquire()
    {
        WGPUSurfaceTexture surfaceTexture;
        WGPU.SurfaceGetCurrentTexture(_gpu.Surface, &surfaceTexture);
        switch (surfaceTexture.status)
        {
            case WGPUSurfaceGetCurrentTextureStatus.SuccessOptimal:
            case WGPUSurfaceGetCurrentTextureStatus.SuccessSuboptimal:
                CurrentTexture = surfaceTexture.texture;
                CurrentView = WGPU.TextureCreateView(CurrentTexture, null);
                return true;
            case WGPUSurfaceGetCurrentTextureStatus.Timeout:
                ReleaseTexture(surfaceTexture.texture);
                return false;
            case WGPUSurfaceGetCurrentTextureStatus.Outdated:
            case WGPUSurfaceGetCurrentTextureStatus.Lost:
                ReleaseTexture(surfaceTexture.texture);
                Resize(Width, Height);
                return false;
            default:
                throw new InvalidOperationException($"wgpuSurfaceGetCurrentTexture failed: {surfaceTexture.status}");
        }
    }

    private static void ReleaseTexture(WGPUTextureImpl* texture)
    {
        if (texture != null)
            WGPU.TextureRelease(texture);
    }

    public override void EndFrame()
    {
        WGPU.SurfacePresent(_gpu.Surface);
        if (CurrentView != null)
            WGPU.TextureViewRelease(CurrentView);
        ReleaseTexture(CurrentTexture);
        CurrentView = null;
        CurrentTexture = null;
    }

    public override void Dispose()
    {
        if (_gpu.Surface != null)
            WGPU.SurfaceUnconfigure(_gpu.Surface);
    }
}
