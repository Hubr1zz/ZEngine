using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// One texture a <see cref="FullscreenPass"/> reads in group 1 (binding = list order). <paramref name="External"/> inputs
/// are not graph resources: the pass supplies their view (<see cref="FullscreenPass.ExternalView"/>), e.g. the froxel
/// volume.
/// </summary>
public readonly record struct PassInput(string Name, WGPUTextureSampleType SampleType, WGPUTextureViewDimension Dimension = WGPUTextureViewDimension._2D, bool External = false);

/// <summary>
/// A full-screen triangle drawn into one graph texture: group 0 = the scene bind group (<see cref="SceneBindings"/>),
/// group 1 = the pass inputs as textures, optionally followed by a linear clamp sampler (binding = input count),
/// optionally group 2 = a pass-owned group of buffers (<see cref="CreateExtraLayout"/> / <see cref="ExtraGroup"/>). Optionally timed with two timestamp query indices; a pass can sit out a frame (<see cref="IsActive"/>).
/// </summary>
public abstract unsafe class FullscreenPass : IRenderPass, ISceneColorReader
{
    private readonly SceneResources _scene;

    /// <summary>The scene resources group 0 is built from.</summary>
    protected SceneResources Scene => _scene;
    private readonly ShadowResources _shadows;
    private readonly PassInput[] _inputs;
    private readonly string[] _reads;
    private readonly string _output;
    private readonly WGPUTextureFormat _format;
    private readonly uint _timerBegin;
    private readonly uint _timerEnd;
    private readonly bool _linearSampler;
    private SceneBindings? _bindings;
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _inputLayout;
    private WGPUBindGroupLayoutImpl* _extraLayout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPURenderPipelineImpl* _pipeline;
    private WGPUBindGroupImpl* _inputGroup;
    private WGPUSamplerImpl* _sampler;
    private int _generation = -1;
    private int _externalGeneration = -1;

    protected FullscreenPass(SceneResources scene, ShadowResources shadows, string name, PassInput[] inputs, string output, WGPUTextureFormat format, uint timerBegin = WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED, uint timerEnd = WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED, bool linearSampler = false)
    {
        _scene = scene;
        _shadows = shadows;
        Name = name;
        _inputs = inputs;
        _reads = [.. inputs.Where(input => !input.External).Select(input => input.Name), .. SceneBindings.Reads];
        _output = output;
        _format = format;
        _timerBegin = timerBegin;
        _timerEnd = timerEnd;
        _linearSampler = linearSampler;
    }

    public string Name { get; }

    public IReadOnlyList<string> Reads => _reads;

    public IReadOnlyList<string> Writes => [_output];

    /// <summary>Render pass label (a u8 literal: static data, so the pointer handed to wgpu cannot move).</summary>
    protected abstract ReadOnlySpan<byte> Label { get; }

    /// <summary>Complete WGSL source (common.wgsl + scene_common.wgsl + the pass shaders).</summary>
    protected abstract string Source(RenderGraph graph);

    /// <summary>False = the pass does nothing this frame (its output keeps the previous contents).</summary>
    protected virtual bool IsActive => true;

    /// <summary>A render feature's pass reading <see cref="RenderStages.SceneColor"/> asks for the copy only on frames it draws.</summary>
    public bool NeedsSceneColor => IsActive;

    /// <summary>View of an <see cref="PassInput.External"/> input.</summary>
    protected virtual WGPUTextureViewImpl* ExternalView(string name) => throw new InvalidOperationException($"{Name}: no external input '{name}'");

    /// <summary>Changes whenever an external input view is replaced (the input group is rebuilt).</summary>
    protected virtual int ExternalGeneration => 0;

    /// <summary>Layout of an optional group 2 owned by the pass (null = none); called once in <see cref="Setup"/>.</summary>
    protected virtual WGPUBindGroupLayoutImpl* CreateExtraLayout(GpuDevice gpu) => null;

    /// <summary>The group 2 bound for this frame (only called when <see cref="CreateExtraLayout"/> returned a layout).</summary>
    protected virtual WGPUBindGroupImpl* ExtraGroup(RenderGraph graph) => null;

    protected static string SceneSource(params string[] shaders) => ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("scene_common.wgsl") + string.Concat(shaders.Select(ShaderLibrary.Load));

    public void Setup(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        var label = Name.ToLowerInvariant();
        _shader = gpu.CreateShader($"{label}.wgsl", Source(graph));
        _bindings = new SceneBindings(graph, _scene, _shadows, label);
        var entries = new List<WGPUBindGroupLayoutEntry>(_inputs.Length + 1);
        for (var i = 0; i < _inputs.Length; i++)
        {
            if (_inputs[i].Dimension == WGPUTextureViewDimension._3D)
                entries.Add(GpuHelpers.Texture3DLayout((uint)i, WGPU.WGPUShaderStage_Fragment, _inputs[i].SampleType));
            else
                entries.Add(GpuHelpers.TextureLayout((uint)i, WGPU.WGPUShaderStage_Fragment, _inputs[i].SampleType));
        }
        if (_linearSampler)
        {
            entries.Add(GpuHelpers.SamplerLayout((uint)_inputs.Length, WGPU.WGPUShaderStage_Fragment));
            _sampler = GpuHelpers.CreateSampler(gpu, "fullscreen.linear_clamp"u8, WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest);
        }
        _inputLayout = GpuHelpers.CreateBindGroupLayout(gpu, $"{label}.inputs.bgl", entries.ToArray());
        _extraLayout = CreateExtraLayout(gpu);
        if (_extraLayout != null)
            _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, $"{label}.layout", [(nint)_bindings.Layout, (nint)_inputLayout, (nint)_extraLayout]);
        else
            _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, $"{label}.layout", [(nint)_bindings.Layout, (nint)_inputLayout]);
        _pipeline = GpuHelpers.CreateRenderPipeline(gpu, label, _pipelineLayout, _shader, [], [_format], WGPUTextureFormat.Undefined);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (!IsActive)
            return;
        var graph = context.Graph;
        if (_generation != graph.Generation || _externalGeneration != ExternalGeneration)
            RebuildInputGroup(graph);
        WGPUPassTimestampWrites* timestamps = null;
        if (context.Timer != null)
            timestamps = context.Timer.Writes(_timerBegin, _timerEnd);
        // Without timer slots of its own (a render feature's pass): its span, when it has one.
        if (timestamps == null)
            timestamps = context.SpanWrites();
        var pass = GpuHelpers.BeginPass(context.Encoder, Label, [GpuHelpers.ClearAttachment(graph.Texture(_output).View, default)], null, timestamps);
        WGPU.RenderPassEncoderSetPipeline(pass, _pipeline);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, _bindings!.Group(graph), 0, null);
        WGPU.RenderPassEncoderSetBindGroup(pass, 1, _inputGroup, 0, null);
        if (_extraLayout != null)
            WGPU.RenderPassEncoderSetBindGroup(pass, 2, ExtraGroup(graph), 0, null);
        WGPU.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
        GpuHelpers.EndPass(pass);
    }

    /// <summary>The bind group of the input textures, made again when the graph's or an external texture was replaced.</summary>
    private void RebuildInputGroup(RenderGraph graph)
    {
        if (_inputGroup != null)
            WGPU.BindGroupRelease(_inputGroup);
        var entries = new List<WGPUBindGroupEntry>(_inputs.Length + 1);
        for (var i = 0; i < _inputs.Length; i++)
        {
            var input = _inputs[i];
            var view = input.External ? ExternalView(input.Name) : graph.Texture(input.Name).View;
            entries.Add(GpuHelpers.TextureEntry((uint)i, view));
        }
        if (_linearSampler)
            entries.Add(GpuHelpers.SamplerEntry((uint)_inputs.Length, _sampler));
        _inputGroup = GpuHelpers.CreateBindGroup(graph.Gpu, $"{Name.ToLowerInvariant()}.inputs.bg", _inputLayout, entries.ToArray());
        _generation = graph.Generation;
        _externalGeneration = ExternalGeneration;
    }

    public virtual void Dispose()
    {
        if (_inputGroup != null)
            WGPU.BindGroupRelease(_inputGroup);
        if (_sampler != null)
            WGPU.SamplerRelease(_sampler);
        if (_pipeline != null)
            WGPU.RenderPipelineRelease(_pipeline);
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        if (_inputLayout != null)
            WGPU.BindGroupLayoutRelease(_inputLayout);
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _bindings?.Dispose();
        _bindings = null;
        _inputGroup = null;
        _sampler = null;
        _pipeline = null;
        _pipelineLayout = null;
        _inputLayout = null;
        _shader = null;
    }
}
