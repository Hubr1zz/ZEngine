using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Builds the depth pyramid (hiz.wgsl) from the finished frame depth, after all opaque and instanced geometry; the next
/// frame's <see cref="InstanceCullPass"/> and <see cref="MeshCullPass"/> test occlusion against it, this frame's
/// <see cref="MeshLateCullPass"/> right after it. Timed as span "hiz". Skipped when <see cref="GpuDrivenResources.HizEnabled"/> is false.
/// </summary>
public sealed unsafe class HiZPass(GpuDrivenResources resources, GBufferLayout layout) : IRenderPass
{
    private const int Group = 8;

    private readonly string[] _reads = [layout.Depth.Name];
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _firstLayout;
    private WGPUBindGroupLayoutImpl* _downLayout;
    private WGPUPipelineLayoutImpl* _firstPipelineLayout;
    private WGPUPipelineLayoutImpl* _downPipelineLayout;
    private WGPUComputePipelineImpl* _first;
    private WGPUComputePipelineImpl* _down;
    private nint[] _groups = [];
    private WGPUBufferImpl* _levelBuffer;
    private uint[] _levelWidths = [];
    private uint[] _levelHeights = [];
    private int _graphGeneration = -1;
    private int _hizGeneration = -1;

    public string Name => "HiZ";

    public IReadOnlyList<string> Reads => _reads;

    public IReadOnlyList<string> Writes => [];

    public void Setup(RenderGraph graph)
    {
        if (!resources.HizEnabled)
            return;
        var gpu = graph.Gpu;
        var compute = WGPU.WGPUShaderStage_Compute;
        _shader = gpu.CreateShader("hiz.wgsl", ShaderLibrary.Load("hiz.wgsl"));
        _firstLayout = GpuHelpers.CreateBindGroupLayout(gpu, "hiz_first.bgl",
        [
            GpuHelpers.TextureLayout(0, compute, WGPUTextureSampleType.Depth),
            GpuHelpers.StorageTextureLayout(2, compute, GpuDrivenResources.HizFormat, WGPUTextureViewDimension._2D),
            GpuHelpers.BufferLayout(3, compute, WGPUBufferBindingType.Uniform),
        ]);
        _downLayout = GpuHelpers.CreateBindGroupLayout(gpu, "hiz_down.bgl",
        [
            GpuHelpers.TextureLayout(1, compute, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.StorageTextureLayout(2, compute, GpuDrivenResources.HizFormat, WGPUTextureViewDimension._2D),
            GpuHelpers.BufferLayout(3, compute, WGPUBufferBindingType.Uniform),
        ]);
        _firstPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "hiz_first.layout", [(nint)_firstLayout]);
        _downPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "hiz_down.layout", [(nint)_downLayout]);
        _first = GpuHelpers.CreateComputePipeline(gpu, "hiz_first", _firstPipelineLayout, _shader, "hiz_first");
        _down = GpuHelpers.CreateComputePipeline(gpu, "hiz_down", _downPipelineLayout, _shader, "hiz_down");
    }

    private void RebuildGroups(RenderGraph graph)
    {
        ReleaseGroups();
        var gpu = graph.Gpu;
        var levels = resources.HizLevelCount;
        var (width, height) = resources.HizDepthSize;
        // Per level: source and destination logical sizes (ceil chain), one 256-byte uniform slot each.
        var slots = new uint[levels * 64];
        _levelWidths = new uint[levels];
        _levelHeights = new uint[levels];
        var srcWidth = (uint)width;
        var srcHeight = (uint)height;
        for (var level = 0; level < levels; level++)
        {
            var dstWidth = (srcWidth + 1) / 2;
            var dstHeight = (srcHeight + 1) / 2;
            slots[level * 64] = srcWidth;
            slots[level * 64 + 1] = srcHeight;
            slots[level * 64 + 2] = dstWidth;
            slots[level * 64 + 3] = dstHeight;
            _levelWidths[level] = dstWidth;
            _levelHeights[level] = dstHeight;
            srcWidth = dstWidth;
            srcHeight = dstHeight;
        }
        _levelBuffer = gpu.CreateBuffer<uint>("hiz.levels", slots, WGPU.WGPUBufferUsage_Uniform);
        _groups = new nint[levels];
        for (var level = 0; level < levels; level++)
        {
            var uniform = new WGPUBindGroupEntry { binding = 3, buffer = _levelBuffer, offset = (ulong)level * 256, size = 16 };
            if (level == 0)
                _groups[0] = (nint)GpuHelpers.CreateBindGroup(gpu, "hiz.0", _firstLayout, [GpuHelpers.TextureEntry(0, graph.Texture(layout.Depth.Name).View), GpuHelpers.TextureEntry(2, resources.HizLevelView(0)), uniform]);
            else
                _groups[level] = (nint)GpuHelpers.CreateBindGroup(gpu, $"hiz.{level}", _downLayout, [GpuHelpers.TextureEntry(1, resources.HizLevelView(level - 1)), GpuHelpers.TextureEntry(2, resources.HizLevelView(level)), uniform]);
        }
        _graphGeneration = graph.Generation;
        _hizGeneration = resources.HizGeneration;
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        var hiz = resources.Hiz;
        if (!resources.HizEnabled || hiz == null)
            return;
        if (_graphGeneration != context.Graph.Generation || _hizGeneration != resources.HizGeneration)
            RebuildGroups(context.Graph);
        var pass = GpuHelpers.BeginComputePass(context.Encoder, "hiz"u8, resources.Spans?.Writes(GpuDrivenResources.SpanHiz));
        for (var level = 0; level < _groups.Length; level++)
        {
            WGPU.ComputePassEncoderSetPipeline(pass, level == 0 ? _first : _down);
            WGPU.ComputePassEncoderSetBindGroup(pass, 0, (WGPUBindGroupImpl*)_groups[level], 0, null);
            WGPU.ComputePassEncoderDispatchWorkgroups(pass, GpuHelpers.Groups((int)_levelWidths[level], Group), GpuHelpers.Groups((int)_levelHeights[level], Group), 1);
        }
        GpuHelpers.EndComputePass(pass);
        resources.MarkHizBuilt();
    }

    private void ReleaseGroups()
    {
        foreach (var group in _groups)
            WGPU.BindGroupRelease((WGPUBindGroupImpl*)group);
        _groups = [];
        if (_levelBuffer != null)
            WGPU.BufferRelease(_levelBuffer);
        _levelBuffer = null;
    }

    public void Dispose()
    {
        ReleaseGroups();
        if (_first != null)
            WGPU.ComputePipelineRelease(_first);
        if (_down != null)
            WGPU.ComputePipelineRelease(_down);
        _first = _down = null;
        if (_firstPipelineLayout != null)
            WGPU.PipelineLayoutRelease(_firstPipelineLayout);
        if (_downPipelineLayout != null)
            WGPU.PipelineLayoutRelease(_downPipelineLayout);
        _firstPipelineLayout = _downPipelineLayout = null;
        if (_firstLayout != null)
            WGPU.BindGroupLayoutRelease(_firstLayout);
        if (_downLayout != null)
            WGPU.BindGroupLayoutRelease(_downLayout);
        _firstLayout = _downLayout = null;
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _shader = null;
    }
}
