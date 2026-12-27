using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Screen-space contact shadows of the main light: compute pass right before <see cref="SsaoPass"/>, marching
/// shadow.contact.steps steps of shadow.contact.length meters toward the light over the depth buffer
/// (contact_shadow.wgsl, mirrored by <see cref="ContactShadowMath"/>). Writes visibility to the intermediate
/// <see cref="Output"/> (R8Unorm, R32Float without texture-formats-tier1); <see cref="SsaoPass"/> copies it into the G
/// channel of ao.small (a write-only storage texture cannot be written one channel at a time by two passes), and lighting
/// multiplies that channel into the main light's shadow factor. Skipped while shadow.contact.enabled = 0 (default; G is
/// then 1). Grass and foliage cards are neither excluded as occluders nor as receivers (docs/渲染收尾.md 第 5 节). Group 0 =
/// the scene bindings (frame, lights, shadow), group 1 = depth, normal, <see cref="AoUniforms"/>, the storage output.
/// </summary>
public sealed unsafe class ContactShadowPass : IRenderPass
{
    public const string Output = "shadow.contact";
    private const int GroupSize = 8;

    private readonly SceneResources _scene;
    private readonly ShadowResources _shadows;
    private readonly AoResources _ao;
    private SceneBindings? _bindings;
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _layout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPUComputePipelineImpl* _pipeline;
    private WGPUBindGroupImpl* _group;
    private int _generation = -1;

    public ContactShadowPass(SceneResources scene, ShadowResources shadows, AoResources ao)
    {
        _scene = scene;
        _shadows = shadows;
        _ao = ao;
    }

    public string Name => "ContactShadow";

    public IReadOnlyList<string> Reads => ["depth", "gbuffer.normal", .. SceneBindings.Reads];

    public IReadOnlyList<string> Writes => [Output];

    /// <summary>Complete WGSL source of the pass for storage format <paramref name="wgslFormat"/> (r8unorm or r32float).</summary>
    public static string Source(string wgslFormat) => ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("scene_common.wgsl") + ShaderLibrary.Load("ao_common.wgsl") + ShaderLibrary.Load("contact_shadow.wgsl").Replace("CONTACT_FORMAT", wgslFormat, StringComparison.Ordinal);

    public void Setup(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        _shader = gpu.CreateShader("contact_shadow.wgsl", Source(_ao.ContactWgslFormat));
        _bindings = new SceneBindings(graph, _scene, _shadows, "contact");
        var compute = WGPU.WGPUShaderStage_Compute;
        _layout = GpuHelpers.CreateBindGroupLayout(gpu, "contact.bgl",
        [
            GpuHelpers.TextureLayout(0, compute, WGPUTextureSampleType.Depth),
            GpuHelpers.TextureLayout(1, compute, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.BufferLayout(2, compute, WGPUBufferBindingType.Uniform),
            GpuHelpers.StorageTextureLayout(3, compute, _ao.ContactFormat, WGPUTextureViewDimension._2D),
        ]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "contact.layout", [(nint)_bindings.Layout, (nint)_layout]);
        _pipeline = GpuHelpers.CreateComputePipeline(gpu, "contact_shadow", _pipelineLayout, _shader);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (!_ao.ContactActive)
            return;
        var graph = context.Graph;
        if (_generation != graph.Generation)
        {
            if (_group != null)
                WGPU.BindGroupRelease(_group);
            _group = GpuHelpers.CreateBindGroup(graph.Gpu, "contact.bg", _layout,
            [
                GpuHelpers.TextureEntry(0, graph.Texture("depth").View),
                GpuHelpers.TextureEntry(1, graph.Texture("gbuffer.normal").View),
                GpuHelpers.BufferEntry(2, _ao.UniformBuffer, (ulong)sizeof(AoUniforms)),
                GpuHelpers.TextureEntry(3, graph.Texture(Output).View),
            ]);
            _generation = graph.Generation;
        }
        WGPUPassTimestampWrites* timestamps = null;
        if (context.Timer != null)
            timestamps = context.Timer.Writes(GpuTimer.ContactBegin, GpuTimer.ContactEnd);
        if (timestamps == null)
            timestamps = context.SpanWrites();
        var pass = GpuHelpers.BeginComputePass(context.Encoder, "contact_shadow"u8, timestamps);
        WGPU.ComputePassEncoderSetPipeline(pass, _pipeline);
        WGPU.ComputePassEncoderSetBindGroup(pass, 0, _bindings!.Group(graph), 0, null);
        WGPU.ComputePassEncoderSetBindGroup(pass, 1, _group, 0, null);
        var (width, height) = graph.SizeOf(Output);
        WGPU.ComputePassEncoderDispatchWorkgroups(pass, GpuHelpers.Groups(width, GroupSize), GpuHelpers.Groups(height, GroupSize), 1);
        GpuHelpers.EndComputePass(pass);
    }

    public void Dispose()
    {
        if (_group != null)
            WGPU.BindGroupRelease(_group);
        if (_pipeline != null)
            WGPU.ComputePipelineRelease(_pipeline);
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        if (_layout != null)
            WGPU.BindGroupLayoutRelease(_layout);
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _bindings?.Dispose();
        _bindings = null;
        _group = null;
        _pipeline = null;
        _pipelineLayout = null;
        _layout = null;
        _shader = null;
    }
}
