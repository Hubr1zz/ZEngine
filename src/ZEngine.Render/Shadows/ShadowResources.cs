using System.Numerics;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// GPU side of shadows and cookies that is not a graph texture: the Shadow uniform, per-layer view matrices
/// (256-byte dynamic-offset slots for the shadow pass), local light matrices (storage, for lighting), the light.cookies
/// array and the samplers. The shadow map textures themselves (shadow.cascades, shadow.local) are graph resources.
/// </summary>
public sealed unsafe class ShadowResources : IDisposable
{
    public const string CascadeResource = "shadow.cascades";
    public const string LocalResource = "shadow.local";
    public const WGPUTextureFormat DepthFormat = WGPUTextureFormat.Depth32Float;

    /// <summary>Uniform dynamic offsets must be multiples of minUniformBufferOffsetAlignment (256 by default).</summary>
    public const int SlotBytes = 256;
    public const int SlotCount = ShadowUniforms.MaxCascades + ShadowSetup.MaxLocalLayers;

    private readonly GpuDevice _gpu;
    private readonly byte[] _slotData = new byte[SlotCount * SlotBytes];
    private float _cookiePeriod = float.NaN;
    private float _cookieOpenness = float.NaN;

    public ShadowResources(GpuDevice gpu)
    {
        _gpu = gpu;
        UniformBuffer = gpu.CreateBuffer("shadow.uniforms", (ulong)sizeof(ShadowUniforms), WGPU.WGPUBufferUsage_Uniform);
        ViewBuffer = gpu.CreateBuffer("shadow.views", SlotCount * SlotBytes, WGPU.WGPUBufferUsage_Uniform);
        LocalMatrixBufferSize = (ulong)(ShadowSetup.MaxLocalLayers * sizeof(Matrix4x4));
        LocalMatrixBuffer = gpu.CreateBuffer("shadow.local_matrices", LocalMatrixBufferSize, WGPU.WGPUBufferUsage_Storage);
        CompareSampler = GpuHelpers.CreateSampler(gpu, "shadow.sampler"u8, WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest, WGPUCompareFunction.Less);
        CookieSampler = GpuHelpers.CreateSampler(gpu, "cookie.sampler"u8, WGPUAddressMode.Repeat, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest);
        CookieTexture = new GpuTexture(gpu, "light.cookies", Cookies.Size, Cookies.Size, WGPUTextureFormat.RGBA8Unorm, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopyDst, Cookies.Layers, 1, true);
        CookieTexture.Upload(gpu, 0, Cookies.WhiteLayer, Cookies.White(), Cookies.Size, Cookies.Size);
    }

    public ShadowFrame Frame { get; } = new();

    public WGPUBufferImpl* UniformBuffer { get; private set; }

    public WGPUBufferImpl* ViewBuffer { get; private set; }

    public WGPUBufferImpl* LocalMatrixBuffer { get; private set; }

    public ulong LocalMatrixBufferSize { get; }

    public WGPUSamplerImpl* CompareSampler { get; private set; }

    public WGPUSamplerImpl* CookieSampler { get; private set; }

    public GpuTexture CookieTexture { get; }

    /// <summary>Exchanges <see cref="UniformBuffer"/> with the one of another view; call it again to put it back.</summary>
    internal void SwapUniforms(ref WGPUBufferImpl* uniforms)
    {
        var own = UniformBuffer;
        UniformBuffer = uniforms;
        uniforms = own;
    }

    /// <summary>Uploads the computed frame (uniform, view slots, local matrices). Lights are written by the renderer.</summary>
    public void Upload()
    {
        var frame = Frame;
        _gpu.Write(UniformBuffer, frame.Uniforms);
        if (frame.Views.Count > 0)
        {
            for (var i = 0; i < frame.Views.Count; i++)
            {
                var matrix = frame.Views[i].ViewProj;
                new ReadOnlySpan<byte>(&matrix, sizeof(Matrix4x4)).CopyTo(_slotData.AsSpan(i * SlotBytes));
            }
            _gpu.Write<byte>(ViewBuffer, 0, _slotData.AsSpan(0, frame.Views.Count * SlotBytes));
        }
        if (frame.LocalLayerCount > 0)
            _gpu.Write<Matrix4x4>(LocalMatrixBuffer, 0, frame.LocalViewProj.AsSpan(0, frame.LocalLayerCount));
    }

    /// <summary>Regenerates the louver layer when its parameters changed. Returns true when it was regenerated.</summary>
    public bool UpdateCookies(RenderSettings settings)
    {
        if (settings.CookieLouverPeriod == _cookiePeriod && settings.LouverOpenness == _cookieOpenness)
            return false;
        _cookiePeriod = settings.CookieLouverPeriod;
        _cookieOpenness = settings.LouverOpenness;
        CookieTexture.Upload(_gpu, 0, Cookies.LouverLayer, Cookies.Louver(_cookiePeriod, _cookieOpenness), Cookies.Size, Cookies.Size);
        return true;
    }

    public void Dispose()
    {
        CookieTexture.Dispose();
        if (CookieSampler != null)
            WGPU.SamplerRelease(CookieSampler);
        if (CompareSampler != null)
            WGPU.SamplerRelease(CompareSampler);
        if (LocalMatrixBuffer != null)
            WGPU.BufferRelease(LocalMatrixBuffer);
        if (ViewBuffer != null)
            WGPU.BufferRelease(ViewBuffer);
        if (UniformBuffer != null)
            WGPU.BufferRelease(UniformBuffer);
        CookieSampler = null;
        CompareSampler = null;
        LocalMatrixBuffer = null;
        ViewBuffer = null;
        UniformBuffer = null;
    }
}
