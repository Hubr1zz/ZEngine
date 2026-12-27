using System.Text;
using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>How a <see cref="ForwardPass"/> combines its color with the picture.</summary>
public enum ForwardBlend
{
    /// <summary>color += source on every channel; needs no sorting (D23). Alpha adds the TAA reactive weight.</summary>
    Additive,

    /// <summary>color = source + color x (1 - source alpha), premultiplied; sorted by the pass itself if it needs it.</summary>
    Premultiplied,

    /// <summary>color = source (refraction: the pass writes what it sampled from <see cref="RenderStages.SceneColor"/>).</summary>
    Replace,
}

/// <summary>
/// What a <see cref="ForwardPass"/> reads and writes. Depth is tested (less-equal against the opaque depth) and, by
/// default, not written; a pass that does not write depth can sample it too. <see cref="WritesMotion"/> adds
/// <see cref="RenderStages.Motion"/> as a second color target (blended like the color), for large surfaces that TAA
/// should not smear.
/// </summary>
public readonly record struct ForwardOptions(ForwardBlend Blend = ForwardBlend.Additive, bool ReadsSceneColor = false, bool WritesDepth = false, bool WritesMotion = false);

/// <summary>
/// Base of a forward pass at <see cref="RenderStage.Forward"/> (D32): draws into the lit and fogged picture
/// (<see cref="FogApplyPass.Output"/>) with the opaque depth attached. Bindings, declared by <see cref="Bindings"/> and
/// prepended by <see cref="ForwardSource"/>:
/// group 0 = the scene group (lights, palette, shadow maps, cookies, probes, fog uniforms; fragment stage);
/// group 1 = <c>vframe</c> (the frame uniforms for the vertex stage), <c>gbuffer_normal</c>, <c>froxel_volume</c> and
/// <c>froxel_sampler</c> (for <c>forward_fog</c>), then <c>scene_color</c> when the pass reads the copy and
/// <c>scene_depth</c> when it does not write depth, then the cluster grid (<c>cluster</c>, <c>cluster_cells</c>,
/// <c>cluster_items</c>: the lights a pixel walks);
/// group 2 = a group of the pass's own (<see cref="CreateExtraLayout"/>, <see cref="ExtraGroup"/>).
/// The shader starts with common.wgsl, scene_common.wgsl and the shared 受光, 调色板 and 雾 fragments
/// (cluster.wgsl, shade_light.wgsl, shade_surface.wgsl, shade_palette.wgsl, shade_fog.wgsl), so a forward object lights, colors and fogs itself the way
/// the deferred passes do. Draw calls come from <see cref="Draw"/>; the pass is timed as its own GPU span.
/// </summary>
public abstract unsafe class ForwardPass : IRenderPass, ISceneColorReader
{
    private readonly SceneResources _scene;
    private readonly ShadowResources _shadows;
    private readonly FroxelResources _froxels;
    private readonly ClusterResources _cluster;
    private readonly GBufferLayout _layout;
    private readonly ForwardOptions _options;
    private readonly string[] _reads;
    private readonly string[] _writes;
    private SceneBindings? _bindings;
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _inputLayout;
    private WGPUBindGroupLayoutImpl* _extraLayout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPURenderPipelineImpl* _pipeline;
    private WGPUBindGroupImpl* _inputGroup;
    private WGPUSamplerImpl* _sampler;
    private int _generation = -1;
    private int _froxelGeneration = -1;

    protected ForwardPass(RenderFeatureContext context, string name, ForwardOptions options = default)
    {
        _scene = context.Scene;
        _shadows = context.Shadows;
        _froxels = context.Froxels;
        _cluster = context.Cluster;
        _layout = context.Layout;
        _options = options;
        Name = name;
        var reads = new List<string>(SceneBindings.Reads) { FogApplyPass.Output, RenderStages.Depth, RenderStages.Normal };
        if (options.ReadsSceneColor)
            reads.Add(RenderStages.SceneColor);
        _reads = [.. reads];
        var writes = new List<string> { FogApplyPass.Output };
        if (options.WritesDepth)
            writes.Add(RenderStages.Depth);
        if (options.WritesMotion)
            writes.Add(RenderStages.Motion);
        _writes = [.. writes];
    }

    public string Name { get; }

    public IReadOnlyList<string> Reads => _reads;

    public IReadOnlyList<string> Writes => _writes;

    /// <summary>The options the pass was made with.</summary>
    protected ForwardOptions Options => _options;

    /// <summary>The scene's GPU copy (buffers for <see cref="ExtraGroup"/>).</summary>
    protected SceneResources Scene => _scene;

    /// <summary>False = the pass draws nothing this frame (and asks for no scene color copy).</summary>
    protected virtual bool IsActive => true;

    public bool NeedsSceneColor => IsActive;

    /// <summary>Complete WGSL source, usually <see cref="ForwardSource"/> with the pass's own files.</summary>
    protected abstract string Source(RenderGraph graph);

    /// <summary>Records the draws; pipeline and groups 0 to 2 are set.</summary>
    protected abstract void Draw(WGPURenderPassEncoderImpl* pass, in PassContext context);

    protected virtual string VertexEntry => "vs_main";

    protected virtual string FragmentEntry => "fs_main";

    /// <summary>Layout of an optional group 2 owned by the pass (null = none); called once in <see cref="Setup"/>.</summary>
    protected virtual WGPUBindGroupLayoutImpl* CreateExtraLayout(GpuDevice gpu) => null;

    /// <summary>The group 2 bound for this frame (only called when <see cref="CreateExtraLayout"/> returned a layout).</summary>
    protected virtual WGPUBindGroupImpl* ExtraGroup(RenderGraph graph) => null;

    /// <summary>The group 1 declarations for <paramref name="options"/> (prepended by <see cref="ForwardSource"/>).</summary>
    public static string Bindings(ForwardOptions options)
    {
        var text = new StringBuilder();
        text.Append("// ---- generated by ForwardPass.Bindings (group 1) ----\n");
        text.Append("@group(1) @binding(0) var<uniform> vframe: Frame;\n");
        text.Append("@group(1) @binding(1) var gbuffer_normal: texture_2d<f32>;\n");
        text.Append("@group(1) @binding(2) var froxel_volume: texture_3d<f32>;\n");
        text.Append("@group(1) @binding(3) var froxel_sampler: sampler;\n");
        if (options.ReadsSceneColor)
            text.Append("@group(1) @binding(4) var scene_color: texture_2d<f32>;\n");
        if (!options.WritesDepth)
            text.Append("@group(1) @binding(5) var scene_depth: texture_depth_2d;\n");
        text.Append("@group(1) @binding(6) var<uniform> cluster: Cluster;\n");
        text.Append("@group(1) @binding(7) var<storage, read> cluster_cells: array<vec2u>;\n");
        text.Append("@group(1) @binding(8) var<storage, read> cluster_items: array<u32>;\n");
        text.Append("// ---- end generated ----\n");
        return text.ToString();
    }

    /// <summary>common.wgsl, scene_common.wgsl, cluster.wgsl, the shared shade_* fragments, the group 1 declarations, then <paramref name="shaders"/> (loaded through <see cref="ShaderLibrary"/>, so hot reload sees them).</summary>
    protected string ForwardSource(params string[] shaders) => ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("scene_common.wgsl") + ShaderLibrary.Load("cluster.wgsl") + ShaderLibrary.Load("shade_light.wgsl") + ShaderLibrary.Load("shade_surface.wgsl") + ShaderLibrary.Load("shade_palette.wgsl") + ShaderLibrary.Load("shade_fog.wgsl") + Bindings(_options) + string.Concat(shaders.Select(ShaderLibrary.Load));

    public void Setup(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        var label = Name.ToLowerInvariant();
        _shader = gpu.CreateShader($"{label}.wgsl", Source(graph));
        _bindings = new SceneBindings(graph, _scene, _shadows, label);
        var fragment = WGPU.WGPUShaderStage_Fragment;
        var entries = new List<WGPUBindGroupLayoutEntry>
        {
            GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Vertex | fragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.TextureLayout(1, fragment, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.Texture3DLayout(2, fragment),
            GpuHelpers.SamplerLayout(3, fragment),
        };
        if (_options.ReadsSceneColor)
            entries.Add(GpuHelpers.TextureLayout(4, fragment, WGPUTextureSampleType.UnfilterableFloat));
        if (!_options.WritesDepth)
            entries.Add(GpuHelpers.TextureLayout(5, fragment, WGPUTextureSampleType.Depth));
        entries.AddRange(ClusterResources.LayoutEntries(6, fragment));
        _inputLayout = GpuHelpers.CreateBindGroupLayout(gpu, $"{label}.forward.bgl", entries.ToArray());
        _sampler = GpuHelpers.CreateSampler(gpu, "forward.linear_clamp"u8, WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest);
        _extraLayout = CreateExtraLayout(gpu);
        if (_extraLayout != null)
            _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, $"{label}.layout", [(nint)_bindings.Layout, (nint)_inputLayout, (nint)_extraLayout]);
        else
            _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, $"{label}.layout", [(nint)_bindings.Layout, (nint)_inputLayout]);
        var formats = new List<WGPUTextureFormat> { RenderStages.ColorFormat };
        if (_options.WritesMotion)
            formats.Add(_layout.Colors.First(channel => channel.Name == RenderStages.Motion).Format);
        var state = new PipelineState(FragmentEntry, _layout.Depth.Format, WGPUCompareFunction.LessEqual, _options.WritesDepth, PremultipliedBlend: _options.Blend == ForwardBlend.Premultiplied, VertexEntry: VertexEntry, AdditiveBlend: _options.Blend == ForwardBlend.Additive);
        _pipeline = GpuDrivenPipelines.CreateRender(gpu, label, _pipelineLayout, _shader, formats.ToArray(), state);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (!IsActive)
            return;
        var graph = context.Graph;
        if (_generation != graph.Generation || _froxelGeneration != _froxels.Generation)
            RebuildInputGroup(graph);
        var depth = new WGPURenderPassDepthStencilAttachment { view = graph.Texture(RenderStages.Depth).View, depthLoadOp = WGPULoadOp.Load, depthStoreOp = WGPUStoreOp.Store };
        if (!_options.WritesDepth)
            depth = new WGPURenderPassDepthStencilAttachment { view = graph.Texture(RenderStages.Depth).View, depthReadOnly = 1 };
        Span<WGPURenderPassColorAttachment> colors =
        [
            new WGPURenderPassColorAttachment { view = graph.Texture(FogApplyPass.Output).View, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store },
            new WGPURenderPassColorAttachment { view = graph.Texture(RenderStages.Motion).View, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store },
        ];
        var count = _options.WritesMotion ? 2 : 1;
        var pass = GpuHelpers.BeginPass(context.Encoder, "forward"u8, colors[..count], &depth, context.SpanWrites());
        WGPU.RenderPassEncoderSetPipeline(pass, _pipeline);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, _bindings!.Group(graph), 0, null);
        WGPU.RenderPassEncoderSetBindGroup(pass, 1, _inputGroup, 0, null);
        if (_extraLayout != null)
            WGPU.RenderPassEncoderSetBindGroup(pass, 2, ExtraGroup(graph), 0, null);
        Draw(pass, context);
        GpuHelpers.EndPass(pass);
    }

    private void RebuildInputGroup(RenderGraph graph)
    {
        if (_inputGroup != null)
            WGPU.BindGroupRelease(_inputGroup);
        var entries = new List<WGPUBindGroupEntry>
        {
            GpuHelpers.BufferEntry(0, _scene.FrameBuffer, (ulong)sizeof(FrameUniforms)),
            GpuHelpers.TextureEntry(1, graph.Texture(RenderStages.Normal).View),
            GpuHelpers.TextureEntry(2, _froxels.IntegratedView),
            GpuHelpers.SamplerEntry(3, _froxels.Sampler),
        };
        if (_options.ReadsSceneColor)
            entries.Add(GpuHelpers.TextureEntry(4, graph.Texture(RenderStages.SceneColor).View));
        if (!_options.WritesDepth)
            entries.Add(GpuHelpers.TextureEntry(5, graph.Texture(RenderStages.Depth).View));
        entries.AddRange(_cluster.Entries(6));
        _inputGroup = GpuHelpers.CreateBindGroup(graph.Gpu, $"{Name.ToLowerInvariant()}.forward.bg", _inputLayout, entries.ToArray());
        _generation = graph.Generation;
        _froxelGeneration = _froxels.Generation;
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
        if (_extraLayout != null)
            WGPU.BindGroupLayoutRelease(_extraLayout);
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
        _extraLayout = null;
        _inputLayout = null;
        _shader = null;
    }
}
