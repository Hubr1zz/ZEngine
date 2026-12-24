using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Renders the depth of every shadow caster into the layers listed in <see cref="ShadowResources.Frame"/>: main light
/// cascades into <c>shadow.cascades</c>, local light layers into <c>shadow.local</c>. Depth-only pipeline with constant and
/// slope depth bias (rebuilt when the bias params change). Emissive (unlit) instances and materials without surface data
/// (<see cref="Material.CastsShadows"/>) do not cast shadows, so lamp geometry and volume boxes do not occlude lights.
/// Dressing foliage casts alpha-tested, wind-moved shadows (shadow_foliage.wgsl, one bind group per foliage material).
/// <see cref="ExtraCasters"/> draw inside the same per-layer render pass (GPU-driven cards, S5).
/// Mesh casters are drawn with one MultiDrawIndexedIndirect per layer from that layer's shadow arguments, which
/// <see cref="MeshCullPass"/> culled against the layer's frustum (slots from the layer's visible list); foliage moves in
/// the wind and is always drawn.
/// </summary>
public sealed unsafe class ShadowPass : IRenderPass
{
    private readonly SceneResources _scene;
    private readonly ShadowResources _shadows;
    private int[] _foliageCasters;
    private WGPUShaderModuleImpl* _foliageShader;
    private WGPUBindGroupLayoutImpl* _foliageLayout;
    private WGPUPipelineLayoutImpl* _foliagePipelineLayout;
    private WGPURenderPipelineImpl* _foliagePipeline;
    private readonly Dictionary<int, nint> _foliageGroups = [];
    private RenderGraph? _graph;
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _bindGroupLayout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPURenderPipelineImpl* _pipeline;
    private WGPUBindGroupImpl* _bindGroup;
    private int _generation = -1;
    private int _biasConst;
    private float _biasSlope;

    public ShadowPass(SceneResources scene, ShadowResources shadows)
    {
        _scene = scene;
        _shadows = shadows;
        _foliageCasters = FoliageCasters(scene.Scene);
    }

    /// <summary>Foliage instances that cast shadows (the other casters come from the run table: !Emissive and CastsShadows).</summary>
    private static int[] FoliageCasters(Scene scene)
    {
        var foliage = new List<int>();
        var instances = scene.Instances;
        for (var i = 0; i < instances.Count; i++)
        {
            var material = scene.Materials[instances[i].MaterialIndex];
            if (material.Foliage && !material.Emissive && material.CastsShadows)
                foliage.Add(i);
        }
        return [.. foliage];
    }

#if DEBUG
    /// <summary>The scene has other instances and materials now (<see cref="Renderer.ReplaceScene"/>).</summary>
    internal void SceneReplaced()
    {
        _foliageCasters = FoliageCasters(_scene.Scene);
        ReleaseFoliageGroups();
        if (_foliageCasters.Length == 0 || _foliageShader != null || _graph == null)
            return;
        SetupFoliage(_graph.Gpu);
        CreateFoliagePipeline(_graph.Gpu);
    }
#endif

    /// <summary>Additional caster sources drawn in every layer's render pass after the mesh casters (see <see cref="IShadowCasters"/>).</summary>
    public List<IShadowCasters> ExtraCasters { get; } = [];

    public string Name => "Shadow";

    public IReadOnlyList<string> Reads => [];

    public IReadOnlyList<string> Writes => [ShadowResources.CascadeResource, ShadowResources.LocalResource];

    public void Setup(RenderGraph graph)
    {
        _graph = graph;
        var gpu = graph.Gpu;
        _shader = gpu.CreateShader("shadow.wgsl", ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("shadow.wgsl"));
        _bindGroupLayout = GpuHelpers.CreateBindGroupLayout(gpu, "shadow.bgl",
        [
            GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.Uniform, hasDynamicOffset: true),
            GpuHelpers.BufferLayout(1, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.ReadOnlyStorage),
        ]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "shadow.layout", [(nint)_bindGroupLayout]);
        if (_foliageCasters.Length > 0)
            SetupFoliage(gpu);
        CreatePipeline(gpu);
        foreach (var casters in ExtraCasters)
            casters.Setup(graph);
    }

    private void SetupFoliage(GpuDevice gpu)
    {
        _foliageShader = gpu.CreateShader("shadow_foliage.wgsl", ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("foliage_common.wgsl") + ShaderLibrary.Load("shadow_foliage.wgsl"));
        var both = WGPU.WGPUShaderStage_Vertex | WGPU.WGPUShaderStage_Fragment;
        _foliageLayout = GpuHelpers.CreateBindGroupLayout(gpu, "shadow.foliage.bgl",
        [
            GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.Uniform, hasDynamicOffset: true),
            GpuHelpers.BufferLayout(1, both, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(2, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(3, both, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.TextureLayout(4, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.Float),
            GpuHelpers.SamplerLayout(5, WGPU.WGPUShaderStage_Fragment),
        ]);
        _foliagePipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "shadow.foliage.layout", [(nint)_foliageLayout]);
    }

    /// <summary>Group 0 of the mesh casters and the foliage groups, rebuilt when the slot buffers were replaced.</summary>
    private void EnsureGroups(GpuDevice gpu)
    {
        var draws = _scene.Draws;
        if (_generation == draws.Generation && _bindGroup != null && (_foliageCasters.Length == 0 || _foliageGroups.Count > 0))
            return;
        if (_bindGroup != null)
            WGPU.BindGroupRelease(_bindGroup);
        _bindGroup = GpuHelpers.CreateBindGroup(gpu, "shadow.bg", _bindGroupLayout,
        [
            GpuHelpers.BufferEntry(0, _shadows.ViewBuffer, 64),
            GpuHelpers.BufferEntry(1, draws.InstanceBuffer, draws.InstanceBytes),
        ]);
        _generation = draws.Generation;
        ReleaseFoliageGroups();
        if (_foliageLayout == null)
            return;
        var instances = _scene.Scene.Instances;
        foreach (var i in _foliageCasters)
        {
            var materialIndex = instances[i].MaterialIndex;
            if (_foliageGroups.ContainsKey(materialIndex))
                continue;
            var material = _scene.Scene.Materials[materialIndex];
            _foliageGroups[materialIndex] = (nint)GpuHelpers.CreateBindGroup(gpu, $"shadow.foliage.{material.Name}", _foliageLayout,
            [
                GpuHelpers.BufferEntry(0, _shadows.ViewBuffer, 64),
                GpuHelpers.BufferEntry(1, draws.InstanceBuffer, draws.InstanceBytes),
                GpuHelpers.BufferEntry(2, _scene.FrameBuffer, (ulong)sizeof(FrameUniforms)),
                GpuHelpers.BufferEntry(3, _scene.MaterialBuffer, _scene.MaterialBufferSize),
                GpuHelpers.TextureEntry(4, _scene.TextureView(material.BaseColorTexture, SceneResources.DefaultTexture.White)),
                GpuHelpers.SamplerEntry(5, _scene.MaterialSampler),
            ]);
        }
    }

    /// <summary>Applies the depth bias params; rebuilds the pipeline when they changed.</summary>
    public void Configure(int biasConst, float biasSlope)
    {
        foreach (var casters in ExtraCasters)
            casters.Configure(biasConst, biasSlope);
        if (biasConst == _biasConst && biasSlope == _biasSlope)
            return;
        _biasConst = biasConst;
        _biasSlope = biasSlope;
        if (_graph == null)
            return;
        if (_pipeline != null)
            WGPU.RenderPipelineRelease(_pipeline);
        _pipeline = null;
        if (_foliagePipeline != null)
            WGPU.RenderPipelineRelease(_foliagePipeline);
        _foliagePipeline = null;
        CreatePipeline(_graph.Gpu);
    }

    private void ReleaseFoliageGroups()
    {
        foreach (var group in _foliageGroups.Values)
            WGPU.BindGroupRelease((WGPUBindGroupImpl*)group);
        _foliageGroups.Clear();
    }

    private void CreatePipeline(GpuDevice gpu)
    {
        var attributes = stackalloc WGPUVertexAttribute[1];
        attributes[0] = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32x3, offset = 0, shaderLocation = 0 };
        var vertexLayout = new WGPUVertexBufferLayout { stepMode = WGPUVertexStepMode.Vertex, arrayStride = Mesh.Stride, attributeCount = 1, attributes = attributes };
        var slot = stackalloc WGPUVertexAttribute[1];
        _pipeline = GpuHelpers.CreateDepthOnlyPipeline(gpu, "shadow", _pipelineLayout, _shader, [vertexLayout, GeometryPass.SlotLayout(slot)], ShadowResources.DepthFormat, _biasConst, _biasSlope);
        CreateFoliagePipeline(gpu);
    }

    private void CreateFoliagePipeline(GpuDevice gpu)
    {
        if (_foliageShader == null)
            return;
        var foliageAttributes = stackalloc WGPUVertexAttribute[3];
        foliageAttributes[0] = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32x3, offset = 0, shaderLocation = 0 };
        foliageAttributes[1] = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32x2, offset = Mesh.UvOffset, shaderLocation = 2 };
        foliageAttributes[2] = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32x3, offset = Mesh.ColorOffset, shaderLocation = 4 };
        var foliageLayout = new WGPUVertexBufferLayout { stepMode = WGPUVertexStepMode.Vertex, arrayStride = Mesh.Stride, attributeCount = 3, attributes = foliageAttributes };
        _foliagePipeline = GpuHelpers.CreateAlphaTestedDepthPipeline(gpu, "shadow.foliage", _foliagePipelineLayout, _foliageShader, [foliageLayout], ShadowResources.DepthFormat, _biasConst, _biasSlope);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        EnsureGroups(context.Graph.Gpu);
        var draws = _scene.Draws;
        var pool = _scene.Pool;
        var views = _shadows.Frame.Views;
        var cascades = context.Graph.Texture(ShadowResources.CascadeResource);
        var local = context.Graph.Texture(ShadowResources.LocalResource);
        for (var v = 0; v < views.Count; v++)
        {
            var view = views[v];
            var texture = view.IsCascade ? cascades : local;
            var depth = new WGPURenderPassDepthStencilAttachment
            {
                view = texture.LayerView(view.Layer),
                depthLoadOp = WGPULoadOp.Clear,
                depthStoreOp = WGPUStoreOp.Store,
                depthClearValue = 1f,
            };
            WGPUPassTimestampWrites* timestamps = null;
            if (context.Timer != null)
            {
                var begin = WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED;
                var end = WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED;
                if (v == 0)
                    begin = GpuTimer.ShadowBegin;
                if (v == views.Count - 1)
                    end = GpuTimer.ShadowEnd;
                timestamps = context.Timer.Writes(begin, end);
            }
            var pass = GpuHelpers.BeginPass(context.Encoder, "shadow"u8, [], &depth, timestamps);
            var offset = (uint)(v * ShadowResources.SlotBytes);
            if (draws.ShadowRunCount > 0)
            {
                WGPU.RenderPassEncoderSetPipeline(pass, _pipeline);
                WGPU.RenderPassEncoderSetBindGroup(pass, 0, _bindGroup, 1, &offset);
                WGPU.RenderPassEncoderSetVertexBuffer(pass, 0, pool.VertexBuffer, 0, pool.VertexBytes);
                WGPU.RenderPassEncoderSetVertexBuffer(pass, 1, draws.VisibleBuffer, 0, draws.VisibleBytes);
                WGPU.RenderPassEncoderSetIndexBuffer(pass, pool.IndexBuffer, WGPUIndexFormat.Uint32, 0, pool.IndexBytes);
                WGPU.RenderPassEncoderMultiDrawIndexedIndirect(pass, draws.ArgsBuffer, draws.ShadowArgsOffset(v), (uint)draws.ShadowRunCount);
            }
            if (_foliagePipeline != null && _foliageCasters.Length > 0)
                DrawFoliage(pass, offset);
            foreach (var casters in ExtraCasters)
                casters.Draw(pass, v);
            GpuHelpers.EndPass(pass);
        }
    }

    private void DrawFoliage(WGPURenderPassEncoderImpl* pass, uint offset)
    {
        var pool = _scene.Pool;
        var instances = _scene.Scene.Instances;
        WGPU.RenderPassEncoderSetPipeline(pass, _foliagePipeline);
        WGPU.RenderPassEncoderSetVertexBuffer(pass, 0, pool.VertexBuffer, 0, pool.VertexBytes);
        WGPU.RenderPassEncoderSetIndexBuffer(pass, pool.IndexBuffer, WGPUIndexFormat.Uint32, 0, pool.IndexBytes);
        foreach (var i in _foliageCasters)
        {
            var range = _scene.MeshRanges[instances[i].MeshIndex];
            if (range.IsEmpty)
                continue;
            WGPU.RenderPassEncoderSetBindGroup(pass, 0, (WGPUBindGroupImpl*)_foliageGroups[instances[i].MaterialIndex], 1, &offset);
            WGPU.RenderPassEncoderDrawIndexed(pass, range.IndexCount, 1, range.FirstIndex, (int)range.BaseVertex, _scene.SlotOf(i));
        }
    }

    public void Dispose()
    {
        ReleaseFoliageGroups();
        if (_foliagePipeline != null)
            WGPU.RenderPipelineRelease(_foliagePipeline);
        if (_foliagePipelineLayout != null)
            WGPU.PipelineLayoutRelease(_foliagePipelineLayout);
        if (_foliageLayout != null)
            WGPU.BindGroupLayoutRelease(_foliageLayout);
        if (_foliageShader != null)
            WGPU.ShaderModuleRelease(_foliageShader);
        _foliagePipeline = null;
        _foliagePipelineLayout = null;
        _foliageLayout = null;
        _foliageShader = null;
        if (_bindGroup != null)
            WGPU.BindGroupRelease(_bindGroup);
        if (_pipeline != null)
            WGPU.RenderPipelineRelease(_pipeline);
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        if (_bindGroupLayout != null)
            WGPU.BindGroupLayoutRelease(_bindGroupLayout);
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _bindGroup = null;
        _pipeline = null;
        _pipelineLayout = null;
        _bindGroupLayout = null;
        _shader = null;
    }
}
