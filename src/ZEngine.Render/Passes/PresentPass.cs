using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Adds the bloom (<c>bloom.up.0</c> x bloom.intensity) to the taa output (<c>hdr.taa</c>), tone maps (present.tonemap: clamp,
/// Reinhard or shoulder) and sRGB-encodes into the final render target (present.wgsl); the vignette (post.vignette after
/// the post zones) multiplies before the tone map, the output dither (post.dither) is added last.
/// </summary>
public sealed unsafe class PresentPass : IRenderPass
{
    private readonly SceneResources _scene;
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _bindGroupLayout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPURenderPipelineImpl* _pipeline;
    private WGPUBindGroupImpl* _bindGroup;
    private WGPUSamplerImpl* _sampler;
    private int _generation = -1;

    public PresentPass(SceneResources scene)
    {
        _scene = scene;
    }

    public string Name => "Present";

    public IReadOnlyList<string> Reads => [TaaPass.Output, BloomPass.UpName(0)];

    public IReadOnlyList<string> Writes => [RenderGraph.Target];

    public void Setup(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        _shader = gpu.CreateShader("present.wgsl", ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("present.wgsl"));
        var fragment = WGPU.WGPUShaderStage_Fragment;
        _bindGroupLayout = GpuHelpers.CreateBindGroupLayout(gpu, "present.bgl", [GpuHelpers.TextureLayout(0, fragment, WGPUTextureSampleType.UnfilterableFloat), GpuHelpers.TextureLayout(1, fragment, WGPUTextureSampleType.Float), GpuHelpers.SamplerLayout(2, fragment), GpuHelpers.BufferLayout(3, fragment, WGPUBufferBindingType.Uniform)]);
        _sampler = GpuHelpers.CreateSampler(gpu, "present.linear_clamp"u8, WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "present.layout", [(nint)_bindGroupLayout]);
        _pipeline = GpuHelpers.CreateRenderPipeline(gpu, "present", _pipelineLayout, _shader, [], [graph.TargetFormat], WGPUTextureFormat.Undefined);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (_generation != context.Graph.Generation)
        {
            if (_bindGroup != null)
                WGPU.BindGroupRelease(_bindGroup);
            var graph = context.Graph;
            _bindGroup = GpuHelpers.CreateBindGroup(graph.Gpu, "present.bg", _bindGroupLayout, [GpuHelpers.TextureEntry(0, graph.Texture(TaaPass.Output).View), GpuHelpers.TextureEntry(1, graph.Texture(BloomPass.UpName(0)).View), GpuHelpers.SamplerEntry(2, _sampler), GpuHelpers.BufferEntry(3, _scene.FrameBuffer, (ulong)sizeof(FrameUniforms))]);
            _generation = context.Graph.Generation;
        }
        WGPUPassTimestampWrites* timestamps = null;
        if (context.Timer != null)
            timestamps = context.Timer.Writes(GpuTimer.PresentBegin, GpuTimer.MainEnd);
        var pass = GpuHelpers.BeginPass(context.Encoder, "present"u8, [GpuHelpers.ClearAttachment(context.TargetView, default)], null, timestamps);
        WGPU.RenderPassEncoderSetPipeline(pass, _pipeline);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, _bindGroup, 0, null);
        WGPU.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
        GpuHelpers.EndPass(pass);
    }

    public void Dispose()
    {
        if (_bindGroup != null)
            WGPU.BindGroupRelease(_bindGroup);
        if (_sampler != null)
            WGPU.SamplerRelease(_sampler);
        if (_pipeline != null)
            WGPU.RenderPipelineRelease(_pipeline);
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        if (_bindGroupLayout != null)
            WGPU.BindGroupLayoutRelease(_bindGroupLayout);
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _bindGroup = null;
        _sampler = null;
        _pipeline = null;
        _pipelineLayout = null;
        _bindGroupLayout = null;
        _shader = null;
    }
}
