using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// The GPU-driven dressing cards as <see cref="IShadowCasters"/>: <see cref="ShadowPass"/> draws them inside each layer's
/// render pass. Alpha-tested, wind-moved depth (instance_shadow.wgsl) from the cull's shadow lists, which hold the cards
/// within shadow.max_distance of the camera (no per-view frustum test yet, docs/S5GPU驱动.md). Grass casts no shadow.
/// Counted in the shadow pass time (GpuTimer). The depth bias follows shadow.bias_const / bias_slope.
/// </summary>
public sealed unsafe class InstancedShadowCasters : IShadowCasters, IDisposable
{
    private readonly GpuDrivenResources _resources;
    private readonly ShadowResources _shadows;
    private readonly int[] _shadowDraws;
    private GpuDevice? _gpu;
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _bindGroupLayout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPURenderPipelineImpl* _pipeline;
    private WGPUBindGroupImpl* _bindGroup;
    private int _biasConst = int.MinValue;
    private float _biasSlope = float.NaN;

    public InstancedShadowCasters(GpuDrivenResources resources, ShadowResources shadows)
    {
        _resources = resources;
        _shadows = shadows;
        var draws = new List<int>();
        foreach (var segment in resources.Layout.Segments)
        {
            if (segment.DrawShadow != InstanceLayout.NoDraw)
                draws.Add((int)segment.DrawShadow);
        }
        _shadowDraws = [.. draws];
    }

    public void Setup(RenderGraph graph)
    {
        if (_shadowDraws.Length == 0)
            return;
        var gpu = graph.Gpu;
        _gpu = gpu;
        var scene = _resources.Scene;
        var stages = WGPU.WGPUShaderStage_Vertex | WGPU.WGPUShaderStage_Fragment;
        _shader = gpu.CreateShader("instance_shadow.wgsl", ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("foliage_common.wgsl") + ShaderLibrary.Load("gpu_instances.wgsl") + ShaderLibrary.Load("instance_shadow.wgsl"));
        _bindGroupLayout = GpuHelpers.CreateBindGroupLayout(gpu, "instance_shadow.bgl",
        [
            GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.Uniform, hasDynamicOffset: true),
            GpuHelpers.BufferLayout(1, stages, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(2, stages, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(3, stages, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(4, stages, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(5, stages, WGPUBufferBindingType.Uniform, hasDynamicOffset: true),
            GpuHelpers.TextureLayout(6, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.Float),
            GpuHelpers.SamplerLayout(7, WGPU.WGPUShaderStage_Fragment),
        ]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "instance_shadow.layout", [(nint)_bindGroupLayout]);
        _bindGroup = GpuHelpers.CreateBindGroup(gpu, "instance_shadow.bg", _bindGroupLayout,
        [
            GpuHelpers.BufferEntry(0, _shadows.ViewBuffer, 64),
            GpuHelpers.BufferEntry(1, _resources.InstanceBuffer, _resources.InstanceBufferSize),
            GpuHelpers.BufferEntry(2, scene.FrameBuffer, (ulong)sizeof(FrameUniforms)),
            GpuHelpers.BufferEntry(3, scene.MaterialBuffer, scene.MaterialBufferSize),
            GpuHelpers.BufferEntry(4, _resources.VisibleBuffer, (ulong)Math.Max(_resources.Layout.VisibleCount, 1) * 4),
            GpuHelpers.BufferEntry(5, _resources.DrawSlotBuffer, (ulong)sizeof(GpuDrawSlot)),
            GpuHelpers.TextureEntry(6, scene.TextureView(_resources.FoliageAtlas, SceneResources.DefaultTexture.White)),
            GpuHelpers.SamplerEntry(7, scene.MaterialSampler),
        ]);
    }

    /// <summary>Applies the shadow depth bias; rebuilds the pipeline when it changed.</summary>
    public void Configure(int biasConst, float biasSlope)
    {
        if (_gpu == null || (biasConst == _biasConst && biasSlope == _biasSlope))
            return;
        _biasConst = biasConst;
        _biasSlope = biasSlope;
        if (_pipeline != null)
            WGPU.RenderPipelineRelease(_pipeline);
        _pipeline = GpuDrivenPipelines.CreateRender(_gpu, "instance_shadow", _pipelineLayout, _shader, [], new PipelineState("fs_main", ShadowResources.DepthFormat, DepthBias: biasConst, DepthBiasSlope: biasSlope));
    }

    public void Draw(WGPURenderPassEncoderImpl* pass, int view)
    {
        if (_shadowDraws.Length == 0 || _pipeline == null)
            return;
        WGPU.RenderPassEncoderSetPipeline(pass, _pipeline);
        WGPU.RenderPassEncoderSetIndexBuffer(pass, _resources.IndexBuffer, WGPUIndexFormat.Uint32, 0, _resources.IndexBufferSize);
        var offsets = stackalloc uint[2];
        offsets[0] = (uint)(view * ShadowResources.SlotBytes);
        foreach (var draw in _shadowDraws)
        {
            offsets[1] = GpuDrivenResources.SlotOffset(draw);
            WGPU.RenderPassEncoderSetBindGroup(pass, 0, _bindGroup, 2, offsets);
            WGPU.RenderPassEncoderDrawIndexedIndirect(pass, _resources.ArgsBuffer, GpuDrivenResources.ArgsOffset(draw));
        }
    }

    public void Dispose()
    {
        if (_bindGroup != null)
            WGPU.BindGroupRelease(_bindGroup);
        _bindGroup = null;
        if (_pipeline != null)
            WGPU.RenderPipelineRelease(_pipeline);
        _pipeline = null;
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        _pipelineLayout = null;
        if (_bindGroupLayout != null)
            WGPU.BindGroupLayoutRelease(_bindGroupLayout);
        _bindGroupLayout = null;
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _shader = null;
    }
}
