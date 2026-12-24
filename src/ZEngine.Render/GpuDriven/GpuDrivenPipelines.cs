using System.Text;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>Fixed-function state of a <see cref="GpuDrivenPipelines.CreateRender"/> pipeline.</summary>
public readonly record struct PipelineState(
    string? FragmentEntry,
    WGPUTextureFormat DepthFormat,
    WGPUCompareFunction DepthCompare = WGPUCompareFunction.Less,
    bool DepthWrite = true,
    int DepthBias = 0,
    float DepthBiasSlope = 0f,
    bool PremultipliedBlend = false,
    string VertexEntry = "vs_main",
    bool AdditiveBlend = false,
    int Samples = 1);

/// <summary>
/// Render pipelines of the GPU-driven passes: no vertex buffers (vertices rebuilt from vertex_index), triangle list, no
/// culling, a chosen vertex entry (default vs_main) and fragment entry, with depth compare / write / bias and optional
/// premultiplied-alpha (water) or additive blending (forward effects) that <see cref="GpuHelpers"/> does not expose.
/// </summary>
public static unsafe class GpuDrivenPipelines
{
    public static WGPURenderPipelineImpl* CreateRender(GpuDevice gpu, string label, WGPUPipelineLayoutImpl* layout, WGPUShaderModuleImpl* shader, ReadOnlySpan<WGPUTextureFormat> colorFormats, in PipelineState state)
    {
        var blendComponent = new WGPUBlendComponent { operation = WGPUBlendOperation.Add, srcFactor = WGPUBlendFactor.One, dstFactor = WGPUBlendFactor.OneMinusSrcAlpha };
        if (state.AdditiveBlend)
            blendComponent.dstFactor = WGPUBlendFactor.One;
        var blend = new WGPUBlendState { color = blendComponent, alpha = blendComponent };
        var blended = state.PremultipliedBlend || state.AdditiveBlend;
        var targets = stackalloc WGPUColorTargetState[Math.Max(colorFormats.Length, 1)];
        for (var i = 0; i < colorFormats.Length; i++)
            targets[i] = new WGPUColorTargetState { format = colorFormats[i], writeMask = WGPU.WGPUColorWriteMask_All, blend = blended ? &blend : null };
        var keep = new WGPUStencilFaceState { compare = WGPUCompareFunction.Always, failOp = WGPUStencilOperation.Keep, depthFailOp = WGPUStencilOperation.Keep, passOp = WGPUStencilOperation.Keep };
        var depthStencil = new WGPUDepthStencilState
        {
            format = state.DepthFormat,
            depthWriteEnabled = state.DepthWrite ? WGPUOptionalBool.True : WGPUOptionalBool.False,
            depthCompare = state.DepthCompare,
            stencilFront = keep,
            stencilBack = keep,
            stencilReadMask = 0xFFFFFFFF,
            stencilWriteMask = 0xFFFFFFFF,
            depthBias = state.DepthBias,
            depthBiasSlopeScale = state.DepthBiasSlope,
        };
        var labelBytes = Encoding.UTF8.GetBytes(label);
        var entryBytes = Encoding.UTF8.GetBytes(state.FragmentEntry ?? "fs_main");
        var vertexBytes = Encoding.UTF8.GetBytes(state.VertexEntry);
        fixed (byte* labelPtr = labelBytes)
        fixed (byte* entryPtr = entryBytes)
        fixed (byte* vertexPtr = vertexBytes)
        {
            var fragment = new WGPUFragmentState
            {
                module = shader,
                entryPoint = new WGPUStringView { data = (sbyte*)entryPtr, length = (nuint)entryBytes.Length },
                targetCount = (nuint)colorFormats.Length,
                targets = targets,
            };
            var descriptor = new WGPURenderPipelineDescriptor
            {
                label = new WGPUStringView { data = (sbyte*)labelPtr, length = (nuint)labelBytes.Length },
                layout = layout,
                vertex = new WGPUVertexState { module = shader, entryPoint = new WGPUStringView { data = (sbyte*)vertexPtr, length = (nuint)vertexBytes.Length } },
                primitive = new WGPUPrimitiveState { topology = WGPUPrimitiveTopology.TriangleList, frontFace = WGPUFrontFace.CCW, cullMode = WGPUCullMode.None },
                depthStencil = state.DepthFormat == WGPUTextureFormat.Undefined ? null : &depthStencil,
                multisample = new WGPUMultisampleState { count = (uint)state.Samples, mask = 0xFFFFFFFF },
                fragment = state.FragmentEntry == null ? null : &fragment,
            };
            var errors = gpu.ErrorCount;
            var pipeline = WGPU.DeviceCreateRenderPipeline(gpu.Device, &descriptor);
            gpu.ThrowIfNewErrors(errors, $"pipeline '{label}'");
            return pipeline;
        }
    }

    /// <summary>Single-mip 2D view of <paramref name="texture"/> (pyramid levels, ping-pong targets).</summary>
    public static WGPUTextureViewImpl* MipView(GpuTexture texture, int mip)
    {
        var descriptor = new WGPUTextureViewDescriptor
        {
            format = texture.Format,
            dimension = WGPUTextureViewDimension._2D,
            baseMipLevel = (uint)mip,
            mipLevelCount = 1,
            baseArrayLayer = 0,
            arrayLayerCount = 1,
            aspect = WGPUTextureAspect.All,
        };
        return WGPU.TextureCreateView(texture.Texture, &descriptor);
    }
}
