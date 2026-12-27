using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Shader, bind groups and pipelines of the mesh G-buffer draws, shared by <see cref="GeometryPass"/> and
/// <see cref="GeometryLatePass"/>. Group 0 = frame uniforms, instance slots, materials, weathering, moisture, slot flags
/// and the previous transforms of moving instances (motion vectors), pen strokes; group 1 =
/// <see cref="MeshDrawResources.MaterialLayout"/>. Meshes with several levels of detail have pipelines of their own while
/// two levels may fade into each other (fs_fade), so the others keep the plain one. The group 0 bind group follows <see cref="MeshDrawResources.Generation"/>.
/// </summary>
internal sealed unsafe class MeshGeometryBindings(SceneResources scene, HatchResources hatch) : IDisposable
{
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _frameLayout;
    private WGPUBindGroupImpl* _frameGroup;
    private int _generation = -1;
    private RenderGraph? _graph;
    private string _label = "";
    private WGPURenderPipelineImpl* _fadePipeline;
    private WGPURenderPipelineImpl* _oneSidedFadePipeline;
    private WGPURenderPipelineImpl* _levelPipeline;

    public WGPUPipelineLayoutImpl* PipelineLayout { get; private set; }

    /// <summary>geometry.wgsl with the slot from the visible list (vertex buffer 1), both sides of every triangle.</summary>
    public WGPURenderPipelineImpl* Pipeline { get; private set; }

    /// <summary>The same without back faces (<see cref="MeshDrawGroup.OneSided"/>).</summary>
    public WGPURenderPipelineImpl* OneSidedPipeline { get; private set; }

    public void Setup(RenderGraph graph, string label)
    {
        var gpu = graph.Gpu;
        _graph = graph;
        _label = label;
        _shader = GeometryPass.CreateShader(gpu);
        var visibility = WGPU.WGPUShaderStage_Vertex | WGPU.WGPUShaderStage_Fragment;
        _frameLayout = GpuHelpers.CreateBindGroupLayout(gpu, $"{label}.bgl",
        [
            GpuHelpers.BufferLayout(0, visibility, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(1, visibility, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(2, visibility, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(3, WGPU.WGPUShaderStage_Fragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.Texture3DLayout(4, WGPU.WGPUShaderStage_Fragment),
            GpuHelpers.SamplerLayout(5, WGPU.WGPUShaderStage_Fragment),
            GpuHelpers.BufferLayout(6, visibility, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(7, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(8, WGPU.WGPUShaderStage_Fragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(9, WGPU.WGPUShaderStage_Fragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.TextureLayout(10, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.Float),
            GpuHelpers.TextureLayout(11, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.Float),
            GpuHelpers.BufferLayout(12, WGPU.WGPUShaderStage_Fragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(13, WGPU.WGPUShaderStage_Fragment, WGPUBufferBindingType.ReadOnlyStorage),
        ]);
        PipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, $"{label}.layout", [(nint)_frameLayout, (nint)scene.Draws.MaterialLayout]);
        Pipeline = GeometryPass.CreatePipeline(graph, label, PipelineLayout, _shader, slotStream: true);
        OneSidedPipeline = GeometryPass.CreatePipeline(graph, $"{label}.one_sided", PipelineLayout, _shader, slotStream: true, cullBackFaces: true);
        // Now rather than when the first such mesh comes into view.
        if (scene.Scene.Streamed != null || scene.Scene.Meshes.Exists(mesh => mesh.Lods.Count > 0))
            CreateFadePipelines();
    }

    private void CreateFadePipelines()
    {
        _fadePipeline = GeometryPass.CreatePipeline(_graph!, $"{_label}.fade", PipelineLayout, _shader, slotStream: true, fragmentEntry: "fs_fade");
        _oneSidedFadePipeline = GeometryPass.CreatePipeline(_graph!, $"{_label}.fade.one_sided", PipelineLayout, _shader, slotStream: true, cullBackFaces: true, fragmentEntry: "fs_fade");
    }

    private WGPURenderPipelineImpl* PipelineOf(in MeshDrawGroup group)
    {
        var draws = scene.Draws;
        if (draws.ShowsLevels)
        {
            if (_levelPipeline == null)
                _levelPipeline = GeometryPass.CreatePipeline(_graph!, $"{_label}.level", PipelineLayout, _shader, slotStream: true, fragmentEntry: "fs_level");
            return _levelPipeline;
        }
        var isOneSided = group.OneSided && draws.CullBackFaces;
        if (!group.HasLods || !draws.IsFading)
            return isOneSided ? OneSidedPipeline : Pipeline;
        if (_fadePipeline == null)
            CreateFadePipelines();
        return isOneSided ? _oneSidedFadePipeline : _fadePipeline;
    }

    /// <summary>Group 0, rebuilt when the slot buffers were replaced.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public WGPUBindGroupImpl* FrameGroup(GpuDevice gpu)
    {
        if (_generation != scene.Draws.Generation || _frameGroup == null)
            RebuildFrameGroup(gpu);
        return _frameGroup;
    }

    private void RebuildFrameGroup(GpuDevice gpu)
    {
        var draws = scene.Draws;
        if (_frameGroup != null)
            WGPU.BindGroupRelease(_frameGroup);
        _frameGroup = GpuHelpers.CreateBindGroup(gpu, "geometry.bg", _frameLayout,
        [
            GpuHelpers.BufferEntry(0, scene.FrameBuffer, (ulong)sizeof(FrameUniforms)),
            GpuHelpers.BufferEntry(1, draws.InstanceBuffer, draws.InstanceBytes),
            GpuHelpers.BufferEntry(2, scene.MaterialBuffer, scene.MaterialBufferSize),
            GpuHelpers.BufferEntry(3, scene.WeatheringBuffer, (ulong)sizeof(GpuWeathering)),
            GpuHelpers.TextureEntry(4, scene.MoistureView),
            GpuHelpers.SamplerEntry(5, scene.MoistureSampler),
            GpuHelpers.BufferEntry(6, draws.FlagBuffer, draws.FlagBytes),
            GpuHelpers.BufferEntry(7, draws.MotionBuffer, draws.MotionBytes),
            GpuHelpers.BufferEntry(8, scene.MoistureBuffer, (ulong)sizeof(GpuMoisture)),
            GpuHelpers.BufferEntry(9, hatch.UniformBuffer, (ulong)sizeof(HatchUniforms)),
            GpuHelpers.TextureEntry(10, hatch.Tile.View),
            GpuHelpers.TextureEntry(11, hatch.Middles.View),
            GpuHelpers.BufferEntry(12, draws.LodBuffer, (ulong)sizeof(MeshLodUniforms)),
            GpuHelpers.BufferEntry(13, draws.BoundsBuffer, draws.BoundsBytes),
        ]);
        _generation = draws.Generation;
    }

    /// <summary>
    /// The indirect mesh draws of the main view: pool buffers, the visible list as vertex buffer 1, one
    /// MultiDrawIndexedIndirect per material group starting at draw <paramref name="argsBase"/> (main or second phase). One-sided
    /// groups are drawn without back faces unless cull.backfaces is off.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void DrawRuns(WGPURenderPassEncoderImpl* pass, uint argsBase)
    {
        var draws = scene.Draws;
        var pool = scene.Pool;
        WGPURenderPipelineImpl* bound = null;
        WGPU.RenderPassEncoderSetVertexBuffer(pass, 0, pool.VertexBuffer, 0, pool.VertexBytes);
        WGPU.RenderPassEncoderSetVertexBuffer(pass, 1, draws.VisibleBuffer, 0, draws.VisibleBytes);
        WGPU.RenderPassEncoderSetIndexBuffer(pass, pool.IndexBuffer, WGPUIndexFormat.Uint32, 0, pool.IndexBytes);
        foreach (var group in draws.Groups)
        {
            var pipeline = PipelineOf(group);
            if (pipeline != bound)
                WGPU.RenderPassEncoderSetPipeline(pass, pipeline);
            bound = pipeline;
            WGPU.RenderPassEncoderSetBindGroup(pass, 1, (WGPUBindGroupImpl*)group.BindGroup, 0, null);
            WGPU.RenderPassEncoderMultiDrawIndexedIndirect(pass, draws.ArgsBuffer, MeshDrawResources.MainArgsOffset(argsBase + group.First), group.Count);
        }
    }

    public void Dispose()
    {
        if (_frameGroup != null)
            WGPU.BindGroupRelease(_frameGroup);
        _frameGroup = null;
        if (Pipeline != null)
            WGPU.RenderPipelineRelease(Pipeline);
        Pipeline = null;
        if (OneSidedPipeline != null)
            WGPU.RenderPipelineRelease(OneSidedPipeline);
        OneSidedPipeline = null;
        if (_fadePipeline != null)
            WGPU.RenderPipelineRelease(_fadePipeline);
        if (_oneSidedFadePipeline != null)
            WGPU.RenderPipelineRelease(_oneSidedFadePipeline);
        if (_levelPipeline != null)
            WGPU.RenderPipelineRelease(_levelPipeline);
        _fadePipeline = _oneSidedFadePipeline = _levelPipeline = null;
        if (PipelineLayout != null)
            WGPU.PipelineLayoutRelease(PipelineLayout);
        PipelineLayout = null;
        if (_frameLayout != null)
            WGPU.BindGroupLayoutRelease(_frameLayout);
        _frameLayout = null;
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _shader = null;
    }
}

/// <summary>
/// Draws the mesh instances into the G-buffer (<see cref="GBufferLayout.GeometryColors"/> plus depth): first the runs
/// the first cull phase found visible (<see cref="MeshCullPass"/>; one MultiDrawIndexedIndirect per material group,
/// slots from the visible list), then dressing foliage directly (geometry_foliage.wgsl: alpha test, wind; never culled,
/// it sways out of its box). Group 1 is one bind group per material (<see cref="MeshDrawResources.MaterialGroup"/>).
/// </summary>
public sealed unsafe class GeometryPass : IRenderPass
{
    private readonly SceneResources _scene;
    private readonly string[] _writes;
    private readonly MeshGeometryBindings _bindings;
    private WGPUShaderModuleImpl* _foliageShader;
    private WGPURenderPipelineImpl* _foliagePipeline;

    public GeometryPass(SceneResources scene, GBufferLayout layout, HatchResources hatch)
    {
        _scene = scene;
        _writes = layout.GeometryColors.Append(layout.Depth).Select(channel => channel.Name).ToArray();
        _bindings = new MeshGeometryBindings(scene, hatch);
    }

#if DEBUG
    /// <summary>The scene has other instances and materials now (<see cref="Renderer.ReplaceScene"/>).</summary>
    internal void SceneReplaced(RenderGraph graph)
    {
        if (_foliagePipeline == null && _scene.Draws.Foliage.Length > 0)
            CreateFoliagePipeline(graph);
    }
#endif

    public string Name => "Geometry";

    public IReadOnlyList<string> Reads => [];

    public IReadOnlyList<string> Writes => _writes;

    public void Setup(RenderGraph graph)
    {
        _bindings.Setup(graph, "geometry");
        if (_scene.Draws.Foliage.Length > 0)
            CreateFoliagePipeline(graph);
    }

    private void CreateFoliagePipeline(RenderGraph graph)
    {
        _foliageShader = graph.Gpu.CreateShader("geometry_foliage.wgsl", ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("foliage_common.wgsl") + ShaderLibrary.Load("geometry_foliage.wgsl"));
        _foliagePipeline = CreatePipeline(graph, "geometry.foliage", _bindings.PipelineLayout, _foliageShader, slotStream: false);
    }

    internal static WGPUShaderModuleImpl* CreateShader(GpuDevice gpu) => gpu.CreateShader("geometry.wgsl", ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("foliage_common.wgsl") + ShaderLibrary.Load("mesh_lod.wgsl") + ShaderLibrary.Load("moisture.wgsl") + ShaderLibrary.Load("weathering.wgsl") + ShaderLibrary.Load("hatch.wgsl") + ShaderLibrary.Load("geometry.wgsl") + ShaderLibrary.Load("hatch_pattern.wgsl"));

    /// <summary>
    /// Pipeline that draws <see cref="Mesh"/> vertices into the G-buffer. <paramref name="slotStream"/>: vertex buffer 1
    /// is the visible list (u32 slot per instance, location 6); without it the shader uses instance_index.
    /// </summary>
    internal static WGPURenderPipelineImpl* CreatePipeline(RenderGraph graph, string label, WGPUPipelineLayoutImpl* layout, WGPUShaderModuleImpl* shader, bool slotStream, bool cullBackFaces = false, string fragmentEntry = "fs_main")
    {
        var attributes = stackalloc WGPUVertexAttribute[6];
        attributes[0] = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32x3, offset = 0, shaderLocation = 0 };
        attributes[1] = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32x3, offset = Mesh.NormalOffset, shaderLocation = 1 };
        attributes[2] = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32x2, offset = Mesh.UvOffset, shaderLocation = 2 };
        attributes[3] = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32x4, offset = Mesh.TangentOffset, shaderLocation = 3 };
        attributes[4] = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32x3, offset = Mesh.ColorOffset, shaderLocation = 4 };
        attributes[5] = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32, offset = Mesh.CavityOffset, shaderLocation = 5 };
        var vertexLayout = new WGPUVertexBufferLayout { stepMode = WGPUVertexStepMode.Vertex, arrayStride = Mesh.Stride, attributeCount = 6, attributes = attributes };
        var formats = graph.Layout.GeometryColors.Select(channel => channel.Format).ToArray();
        if (!slotStream)
            return GpuHelpers.CreateRenderPipeline(graph.Gpu, label, layout, shader, [vertexLayout], formats, graph.Layout.Depth.Format);
        var slot = stackalloc WGPUVertexAttribute[1];
        return GpuHelpers.CreateRenderPipeline(graph.Gpu, label, layout, shader, [vertexLayout, SlotLayout(slot)], formats, graph.Layout.Depth.Format, cullBackFaces, fragmentEntry);
    }

    /// <summary>Vertex buffer layout of the visible list: one u32 slot per instance at location 6 (fills <paramref name="attribute"/>, which must outlive the pipeline creation).</summary>
    internal static WGPUVertexBufferLayout SlotLayout(WGPUVertexAttribute* attribute)
    {
        *attribute = new WGPUVertexAttribute { format = WGPUVertexFormat.Uint32, offset = 0, shaderLocation = 6 };
        return new WGPUVertexBufferLayout { stepMode = WGPUVertexStepMode.Instance, arrayStride = sizeof(uint), attributeCount = 1, attributes = attribute };
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        var layout = context.Graph.Layout;
        // Indexed loop over Colors instead of GeometryColors (LINQ): the frame allocates no managed memory (S5 check).
        var channels = layout.Colors;
        Span<WGPURenderPassColorAttachment> attachments = stackalloc WGPURenderPassColorAttachment[channels.Count];
        var count = 0;
        for (var i = 0; i < channels.Count; i++)
        {
            if (channels[i].WrittenByGeometry)
                attachments[count++] = GpuHelpers.ClearAttachment(context.Graph.Texture(channels[i].Name).View, default);
        }
        var colors = attachments[..count];
        var depth = new WGPURenderPassDepthStencilAttachment
        {
            view = context.Graph.Texture(layout.Depth.Name).View,
            depthLoadOp = WGPULoadOp.Clear,
            depthStoreOp = WGPUStoreOp.Store,
            depthClearValue = 1f,
        };
        WGPUPassTimestampWrites* timestamps = null;
        if (context.Timer != null)
            timestamps = context.Timer.Writes(GpuTimer.MainBegin, WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED);
        if (timestamps == null)
            timestamps = context.SpanWrites();
        var pass = GpuHelpers.BeginPass(context.Encoder, "geometry"u8, colors, &depth, timestamps);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, _bindings.FrameGroup(context.Graph.Gpu), 0, null);
        if (_scene.Draws.MainRunCount > 0)
            _bindings.DrawRuns(pass, 0);
        if (_foliagePipeline != null && _scene.Draws.Foliage.Length > 0)
            DrawFoliage(pass);
        GpuHelpers.EndPass(pass);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    private void DrawFoliage(WGPURenderPassEncoderImpl* pass)
    {
        var draws = _scene.Draws;
        var pool = _scene.Pool;
        var instances = _scene.Scene.Instances;
        WGPU.RenderPassEncoderSetPipeline(pass, _foliagePipeline);
        WGPU.RenderPassEncoderSetVertexBuffer(pass, 0, pool.VertexBuffer, 0, pool.VertexBytes);
        WGPU.RenderPassEncoderSetIndexBuffer(pass, pool.IndexBuffer, WGPUIndexFormat.Uint32, 0, pool.IndexBytes);
        var boundMaterial = -1;
        foreach (var i in draws.Foliage)
        {
            var range = _scene.MeshRanges[instances[i].MeshIndex];
            if (range.IsEmpty)
                continue;
            var materialIndex = instances[i].MaterialIndex;
            if (materialIndex != boundMaterial)
            {
                WGPU.RenderPassEncoderSetBindGroup(pass, 1, draws.MaterialGroup(materialIndex), 0, null);
                boundMaterial = materialIndex;
            }
            WGPU.RenderPassEncoderDrawIndexed(pass, range.IndexCount, 1, range.FirstIndex, (int)range.BaseVertex, draws.SlotOf(i));
        }
    }

    public void Dispose()
    {
        _bindings.Dispose();
        if (_foliagePipeline != null)
            WGPU.RenderPipelineRelease(_foliagePipeline);
        if (_foliageShader != null)
            WGPU.ShaderModuleRelease(_foliageShader);
        _foliagePipeline = null;
        _foliageShader = null;
    }
}

/// <summary>
/// Second occlusion phase: draws the runs <see cref="MeshLateCullPass"/> recovered (hidden in last frame's pyramid,
/// visible in this frame's) into the same G-buffer and depth, loading what Geometry wrote. Skipped when the first phase
/// tested no occlusion.
/// </summary>
public sealed unsafe class GeometryLatePass : IRenderPass
{
    private readonly SceneResources _scene;
    private readonly string[] _writes;
    private readonly MeshGeometryBindings _bindings;

    public GeometryLatePass(SceneResources scene, GBufferLayout layout, HatchResources hatch)
    {
        _scene = scene;
        _writes = layout.GeometryColors.Append(layout.Depth).Select(channel => channel.Name).ToArray();
        _bindings = new MeshGeometryBindings(scene, hatch);
    }

    public string Name => "GeometryLate";

    public IReadOnlyList<string> Reads => _writes;

    public IReadOnlyList<string> Writes => _writes;

    public void Setup(RenderGraph graph) => _bindings.Setup(graph, "geometry.late");

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        var draws = _scene.Draws;
        if (!draws.LateActive)
            return;
        var layout = context.Graph.Layout;
        var channels = layout.Colors;
        Span<WGPURenderPassColorAttachment> attachments = stackalloc WGPURenderPassColorAttachment[channels.Count];
        var count = 0;
        for (var i = 0; i < channels.Count; i++)
        {
            if (!channels[i].WrittenByGeometry)
                continue;
            attachments[count] = GpuHelpers.ClearAttachment(context.Graph.Texture(channels[i].Name).View, default);
            attachments[count].loadOp = WGPULoadOp.Load;
            count++;
        }
        var colors = attachments[..count];
        var depth = new WGPURenderPassDepthStencilAttachment
        {
            view = context.Graph.Texture(layout.Depth.Name).View,
            depthLoadOp = WGPULoadOp.Load,
            depthStoreOp = WGPUStoreOp.Store,
        };
        var pass = GpuHelpers.BeginPass(context.Encoder, "geometry.late"u8, colors, &depth, null);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, _bindings.FrameGroup(context.Graph.Gpu), 0, null);
        _bindings.DrawRuns(pass, draws.CurrentCull.LateArgsBase);
        GpuHelpers.EndPass(pass);
    }

    public void Dispose() => _bindings.Dispose();
}
