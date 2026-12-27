using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Grass sheet, drawing (sheet_draw.wgsl): the sky behind the deferred objects, then floor, near and far
/// blades, relief ground and plain, near things first. With sheet.msaa = 4 picture and depth are copied into 4x
/// multisampled targets first, the grass is drawn there, and the result is resolved back into <c>hdr.fog</c> and
/// <c>depth</c> (nearest sample), so water and particles that follow are hidden by the grass. The deferred objects
/// themselves keep one sample per pixel: their outlines against each other are left to SMAA or TAA. Lights besides the main
/// one (sheet_light.wgsl) need pipelines of their own, made when such a light first shows up: without one the grass costs and
/// looks the same as if they did not exist.
/// </summary>
public sealed unsafe class GrassSheetDrawPass : IRenderPass
{
    private const string Color = FogApplyPass.Output;
    private const string Depth = RenderStages.Depth;

    private static readonly string[] _shaders = ["common.wgsl", "scene_common.wgsl", "shade_light.wgsl", "shade_palette.wgsl", "transmission.wgsl", "cluster.wgsl", "shade_fog.wgsl", "sheet_common.wgsl", "sheet_blade.wgsl", "sheet_root.wgsl", "sheet_light.wgsl", "sheet_draw.wgsl"];

    private readonly GrassSheetResources _sheet;
    private readonly SceneResources _scene;
    private readonly ShadowResources _shadows;
    private readonly FroxelResources _froxels;
    private readonly ClusterResources _cluster;
    private readonly string[] _reads;
    private SceneBindings? _bindings;
    private DrawPipelines? _plain;
    private DrawPipelines? _lit;
    private ScreenStep? _sky;
    private ScreenStep? _fill;
    private ScreenStep? _resolveDepth;
    private WGPUBindGroupLayoutImpl* _layout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPUBindGroupImpl* _group;
    private GpuTexture? _color;
    private GpuTexture? _depth;
    private int _graphGeneration = -1;
    private int _sheetGeneration = -1;
    private int _froxelGeneration = -1;

    public GrassSheetDrawPass(GrassSheetResources sheet, SceneResources scene, ShadowResources shadows, FroxelResources froxels, ClusterResources cluster)
    {
        _sheet = sheet;
        _scene = scene;
        _shadows = shadows;
        _froxels = froxels;
        _cluster = cluster;
        _reads = [.. SceneBindings.Reads, Color, Depth];
    }

    public string Name => "SheetDraw";

    public IReadOnlyList<string> Reads => _reads;

    public IReadOnlyList<string> Writes => [Color, Depth];

    public void Setup(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        var fragment = WGPU.WGPUShaderStage_Fragment;
        var both = WGPU.WGPUShaderStage_Vertex | fragment;
        _bindings = new SceneBindings(graph, _scene, _shadows, "sheet_draw");
        _layout = GpuHelpers.CreateBindGroupLayout(gpu, "sheet_draw.bgl",
        [
            GpuHelpers.BufferLayout(0, both, WGPUBufferBindingType.Uniform),
            GpuHelpers.TextureLayout(1, both, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.TextureLayout(2, both, WGPUTextureSampleType.Float),
            GpuHelpers.TextureLayout(3, fragment, WGPUTextureSampleType.Float),
            GpuHelpers.TextureLayout(4, fragment, WGPUTextureSampleType.Float),
            GpuHelpers.TextureLayout(5, fragment, WGPUTextureSampleType.Float),
            GpuHelpers.SamplerLayout(6, both),
            GpuHelpers.BufferLayout(7, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.Texture3DLayout(8, fragment),
            GpuHelpers.SamplerLayout(9, fragment),
            GpuHelpers.BufferLayout(10, fragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(11, fragment, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(12, fragment, WGPUBufferBindingType.ReadOnlyStorage),
        ]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "sheet_draw.layout", [(nint)_bindings.Layout, (nint)_layout]);
        _plain = new DrawPipelines(gpu, _pipelineLayout, false);

        var screen = ShaderLibrary.Load("sheet_screen.wgsl");
        var depthInput = GpuHelpers.TextureLayout(1, fragment, WGPUTextureSampleType.Depth);
        _sky = new ScreenStep(gpu, "sheet_sky", string.Concat(new[] { "common.wgsl", "scene_common.wgsl", "shade_fog.wgsl", "sheet_common.wgsl", "sheet_sky.wgsl" }.Select(ShaderLibrary.Load)), [GpuHelpers.BufferLayout(0, fragment, WGPUBufferBindingType.Uniform), depthInput, GpuHelpers.Texture3DLayout(2, fragment), GpuHelpers.SamplerLayout(3, fragment)], [RenderStages.ColorFormat], new PipelineState("fs_main", WGPUTextureFormat.Undefined), _bindings.Layout);
        var always = new PipelineState("fs_main", graph.Layout.Depth.Format, WGPUCompareFunction.Always);
        _fill = new ScreenStep(gpu, "sheet_fill", screen + ShaderLibrary.Load("sheet_fill.wgsl"), [GpuHelpers.TextureLayout(0, fragment, WGPUTextureSampleType.UnfilterableFloat), depthInput], [RenderStages.ColorFormat], always with { Samples = 4 });
        _resolveDepth = new ScreenStep(gpu, "sheet_depth", screen + ShaderLibrary.Load("sheet_depth.wgsl"), [GpuHelpers.TextureLayout(0, fragment, WGPUTextureSampleType.Depth, multisampled: true)], [], always);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (!_sheet.Active)
            return;
        var graph = context.Graph;
        var multisampled = _sheet.Samples > 1;
        if (_graphGeneration != graph.Generation || _sheetGeneration != _sheet.Generation || _froxelGeneration != _froxels.Generation || multisampled != (_color != null))
            Rebuild(graph, multisampled);
        var pipelines = HasOtherLights(_shadows.Frame) ? _lit ?? CreateLit(graph.Gpu) : _plain!;
        var color = graph.Texture(Color).View;
        var depth = graph.Texture(Depth).View;

        var pass = GpuHelpers.BeginPass(context.Encoder, "sheet_sky"u8, [ColorAttachment(color, WGPULoadOp.Load, WGPUStoreOp.Store)], null, context.SpanWrites(true, false));
        _sky!.Draw(pass, _bindings!.Group(graph));
        GpuHelpers.EndPass(pass);

        if (!multisampled)
        {
            var direct = DepthAttachment(depth, WGPULoadOp.Load);
            pass = GpuHelpers.BeginPass(context.Encoder, "sheet_draw"u8, [ColorAttachment(color, WGPULoadOp.Load, WGPUStoreOp.Store)], &direct, context.SpanWrites(false, true));
            Draw(graph, pass, pipelines.Single);
            GpuHelpers.EndPass(pass);
            return;
        }
        // The picture is read by the fill, so the resolve goes back into it only after the copy below.
        var samples = DepthAttachment(_depth!.View, WGPULoadOp.Clear);
        pass = GpuHelpers.BeginPass(context.Encoder, "sheet_fill"u8, [ColorAttachment(_color!.View, WGPULoadOp.Clear, WGPUStoreOp.Store)], &samples);
        _fill!.Draw(pass);
        GpuHelpers.EndPass(pass);
        samples.depthLoadOp = WGPULoadOp.Load;
        var resolved = ColorAttachment(_color.View, WGPULoadOp.Load, WGPUStoreOp.Discard);
        resolved.resolveTarget = color;
        pass = GpuHelpers.BeginPass(context.Encoder, "sheet_draw"u8, [resolved], &samples);
        Draw(graph, pass, pipelines.Multisampled);
        GpuHelpers.EndPass(pass);
        var nearest = DepthAttachment(depth, WGPULoadOp.Clear);
        pass = GpuHelpers.BeginPass(context.Encoder, "sheet_depth"u8, [], &nearest, context.SpanWrites(false, true));
        _resolveDepth!.Draw(pass);
        GpuHelpers.EndPass(pass);
    }

    private DrawPipelines CreateLit(GpuDevice gpu) => _lit = new DrawPipelines(gpu, _pipelineLayout, true);

    // Any light but the main one, which the look of the sheet is made for.
    private static bool HasOtherLights(ShadowFrame frame)
    {
        for (var i = 0u; i < frame.LightCount; i++)
        {
            if (i != frame.Uniforms.MainLight && frame.Lights[i].Intensity > 0f)
                return true;
        }
        return false;
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    private void Draw(RenderGraph graph, WGPURenderPassEncoderImpl* pass, SampledPipelines pipelines)
    {
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, _bindings!.Group(graph), 0, null);
        WGPU.RenderPassEncoderSetBindGroup(pass, 1, _group, 0, null);
        WGPU.RenderPassEncoderSetIndexBuffer(pass, _sheet.GridIndexBuffer, WGPUIndexFormat.Uint32, 0, _sheet.GridIndexBytes);
        WGPU.RenderPassEncoderSetPipeline(pass, pipelines.Floor);
        WGPU.RenderPassEncoderDrawIndexed(pass, _sheet.FloorIndexCount, 1, 0, 0, 0);
        WGPU.RenderPassEncoderSetIndexBuffer(pass, _sheet.BladeIndexBuffer, WGPUIndexFormat.Uint16, 0, (GrassSheetResources.NearSegments + GrassSheetResources.FarSegments) * 6 * sizeof(ushort));
        WGPU.RenderPassEncoderSetPipeline(pass, pipelines.Blades);
        WGPU.RenderPassEncoderDrawIndexedIndirect(pass, _sheet.DrawBuffer, 0);
        WGPU.RenderPassEncoderDrawIndexedIndirect(pass, _sheet.DrawBuffer, GrassSheetResources.DrawStride);
        if (_sheet.HasRelief)
        {
            WGPU.RenderPassEncoderSetIndexBuffer(pass, _sheet.GridIndexBuffer, WGPUIndexFormat.Uint32, 0, _sheet.GridIndexBytes);
            WGPU.RenderPassEncoderSetPipeline(pass, pipelines.Relief);
            WGPU.RenderPassEncoderDrawIndexed(pass, _sheet.ReliefIndexCount, 1, _sheet.FloorIndexCount, 0, 0);
        }
        WGPU.RenderPassEncoderSetPipeline(pass, pipelines.Plain);
        WGPU.RenderPassEncoderDraw(pass, 6, 1, 0, 0);
    }

    private static WGPURenderPassColorAttachment ColorAttachment(WGPUTextureViewImpl* view, WGPULoadOp load, WGPUStoreOp store) => new() { view = view, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = load, storeOp = store };

    private static WGPURenderPassDepthStencilAttachment DepthAttachment(WGPUTextureViewImpl* view, WGPULoadOp load) => new() { view = view, depthLoadOp = load, depthStoreOp = WGPUStoreOp.Store, depthClearValue = 1f };

    private void Rebuild(RenderGraph graph, bool multisampled)
    {
        var gpu = graph.Gpu;
        ReleaseTargets();
        var depth = graph.Texture(Depth);
        if (multisampled)
        {
            _color = new GpuTexture(gpu, "sheet.color_msaa", graph.Width, graph.Height, RenderStages.ColorFormat, WGPU.WGPUTextureUsage_RenderAttachment, samples: 4);
            _depth = new GpuTexture(gpu, "sheet.depth_msaa", graph.Width, graph.Height, depth.Format, WGPU.WGPUTextureUsage_RenderAttachment | WGPU.WGPUTextureUsage_TextureBinding, samples: 4);
            _fill!.Bind([GpuHelpers.TextureEntry(0, graph.Texture(Color).View), GpuHelpers.TextureEntry(1, depth.View)]);
            _resolveDepth!.Bind([GpuHelpers.TextureEntry(0, _depth.View)]);
        }
        var uniform = GpuHelpers.BufferEntry(0, _sheet.UniformBuffer, (ulong)sizeof(GrassSheetUniforms));
        _sky!.Bind([uniform, GpuHelpers.TextureEntry(1, depth.View), GpuHelpers.TextureEntry(2, _froxels.IntegratedView), GpuHelpers.SamplerEntry(3, _froxels.Sampler)]);
        if (_group != null)
            WGPU.BindGroupRelease(_group);
        _group = GpuHelpers.CreateBindGroup(gpu, "sheet_draw.bg", _layout,
        [
            uniform,
            GpuHelpers.TextureEntry(1, _sheet.Field.View),
            GpuHelpers.TextureEntry(2, _sheet.Land.View),
            GpuHelpers.TextureEntry(3, _sheet.Mask.View),
            GpuHelpers.TextureEntry(4, _sheet.Tuft.View),
            GpuHelpers.TextureEntry(5, _sheet.Ramp.View),
            GpuHelpers.SamplerEntry(6, _sheet.Sampler),
            GpuHelpers.BufferEntry(7, _sheet.BladeBuffer, _sheet.BladeBytes),
            GpuHelpers.TextureEntry(8, _froxels.IntegratedView),
            GpuHelpers.SamplerEntry(9, _froxels.Sampler),
            GpuHelpers.BufferEntry(10, _cluster.UniformBuffer, (ulong)sizeof(ClusterUniforms)),
            GpuHelpers.BufferEntry(11, _cluster.CellBuffer, _cluster.CellBufferSize),
            GpuHelpers.BufferEntry(12, _cluster.ItemBuffer, _cluster.ItemBufferSize),
        ]);
        _graphGeneration = graph.Generation;
        _sheetGeneration = _sheet.Generation;
        _froxelGeneration = _froxels.Generation;
    }

    private void ReleaseTargets()
    {
        _color?.Dispose();
        _depth?.Dispose();
        _color = null;
        _depth = null;
    }

    public void Dispose()
    {
        ReleaseTargets();
        _plain?.Dispose();
        _lit?.Dispose();
        _sky?.Dispose();
        _fill?.Dispose();
        _resolveDepth?.Dispose();
        if (_group != null)
            WGPU.BindGroupRelease(_group);
        _group = null;
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        _pipelineLayout = null;
        if (_layout != null)
            WGPU.BindGroupLayoutRelease(_layout);
        _layout = null;
        _bindings?.Dispose();
        _bindings = null;
    }

    /// <summary>sheet_draw.wgsl with or without the lights besides the main one, for both sample counts.</summary>
    private sealed class DrawPipelines : IDisposable
    {
        private WGPUShaderModuleImpl* _shader;

        public DrawPipelines(GpuDevice gpu, WGPUPipelineLayoutImpl* layout, bool lights)
        {
            var source = string.Concat(_shaders.Select(ShaderLibrary.Load));
            _shader = gpu.CreateShader(lights ? "sheet_draw.lights.wgsl" : "sheet_draw.wgsl", source + (lights ? "\nconst SHEET_LIGHTS = true;\n" : "\nconst SHEET_LIGHTS = false;\n"));
            Single = new SampledPipelines(gpu, layout, _shader, 1);
            Multisampled = new SampledPipelines(gpu, layout, _shader, 4);
        }

        public SampledPipelines Single { get; }
        public SampledPipelines Multisampled { get; }

        public void Dispose()
        {
            Single.Dispose();
            Multisampled.Dispose();
            if (_shader != null)
                WGPU.ShaderModuleRelease(_shader);
            _shader = null;
        }
    }

    /// <summary>The four pipelines of one shader module for one sample count.</summary>
    private sealed class SampledPipelines : IDisposable
    {
        public SampledPipelines(GpuDevice gpu, WGPUPipelineLayoutImpl* layout, WGPUShaderModuleImpl* shader, int samples)
        {
            Floor = Create(gpu, layout, shader, samples, "vs_floor", "fs_floor");
            Blades = Create(gpu, layout, shader, samples, "vs_blade", "fs_blade");
            Relief = Create(gpu, layout, shader, samples, "vs_relief", "fs_ground");
            Plain = Create(gpu, layout, shader, samples, "vs_plain", "fs_ground");
        }

        public WGPURenderPipelineImpl* Floor { get; private set; }
        public WGPURenderPipelineImpl* Blades { get; private set; }
        public WGPURenderPipelineImpl* Relief { get; private set; }
        public WGPURenderPipelineImpl* Plain { get; private set; }

        private static WGPURenderPipelineImpl* Create(GpuDevice gpu, WGPUPipelineLayoutImpl* layout, WGPUShaderModuleImpl* shader, int samples, string vertex, string fragment)
        {
            return GpuDrivenPipelines.CreateRender(gpu, $"sheet.{vertex}.{samples}x", layout, shader, [RenderStages.ColorFormat], new PipelineState(fragment, WGPUTextureFormat.Depth32Float, VertexEntry: vertex, Samples: samples));
        }

        public void Dispose()
        {
            foreach (var pipeline in new[] { (nint)Floor, (nint)Blades, (nint)Relief, (nint)Plain })
            {
                if (pipeline != 0)
                    WGPU.RenderPipelineRelease((WGPURenderPipelineImpl*)pipeline);
            }
            Floor = Blades = Relief = Plain = null;
        }
    }
}
