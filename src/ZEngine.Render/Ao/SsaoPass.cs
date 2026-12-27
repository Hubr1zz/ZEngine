using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// D22 小尺度 AO: compute pass between the G-buffer (after Decal) and Lighting. GTAO ported from XeGTAO
/// (ssao_gtao.wgsl, MIT) over depth and G-buffer normals, ao.samples taps per pixel at full resolution, radius ao.radius;
/// writes the visibility to the R channel of <see cref="Output"/> (RG8Unorm, RGBA8Unorm without texture-formats-tier1).
/// No blur: TAA converges the per-frame noise. The G channel is the main light's contact shadow visibility: the result of
/// <see cref="ContactShadowPass"/> (which runs just before) while shadow.contact.enabled = 1, else 1; the lighting pass
/// reads both from this one texture (its sampled texture count is at the wgpu limit of 16). Skipped while ao.strength = 0
/// and contact shadows are off (lighting then uses 1 for both); with only contact shadows on, R is 1. Group 0 = the scene
/// bindings (frame uniforms), group 1 = depth, normal, <see cref="AoUniforms"/>, the storage output, the contact shadow texture.
/// </summary>
public sealed unsafe class SsaoPass : IRenderPass
{
    public const string Output = "ao.small";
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

    public SsaoPass(SceneResources scene, ShadowResources shadows, AoResources ao)
    {
        _scene = scene;
        _shadows = shadows;
        _ao = ao;
    }

    public string Name => "Ssao";

    public IReadOnlyList<string> Reads => ["depth", "gbuffer.normal", ContactShadowPass.Output, .. SceneBindings.Reads];

    public IReadOnlyList<string> Writes => [Output];

    /// <summary>Complete WGSL source of the pass for storage format <paramref name="wgslFormat"/> (rg8unorm or rgba8unorm).</summary>
    public static string Source(string wgslFormat) => ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("scene_common.wgsl") + ShaderLibrary.Load("ao_common.wgsl") + ShaderLibrary.Load("ssao_gtao.wgsl").Replace("AO_FORMAT", wgslFormat, StringComparison.Ordinal);

    public void Setup(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        _shader = gpu.CreateShader("ssao_gtao.wgsl", Source(_ao.WgslFormat));
        _bindings = new SceneBindings(graph, _scene, _shadows, "ssao");
        var compute = WGPU.WGPUShaderStage_Compute;
        _layout = GpuHelpers.CreateBindGroupLayout(gpu, "ssao.bgl",
        [
            GpuHelpers.TextureLayout(0, compute, WGPUTextureSampleType.Depth),
            GpuHelpers.TextureLayout(1, compute, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.BufferLayout(2, compute, WGPUBufferBindingType.Uniform),
            GpuHelpers.StorageTextureLayout(3, compute, _ao.Format, WGPUTextureViewDimension._2D),
            GpuHelpers.TextureLayout(4, compute, WGPUTextureSampleType.UnfilterableFloat),
        ]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "ssao.layout", [(nint)_bindings.Layout, (nint)_layout]);
        _pipeline = GpuHelpers.CreateComputePipeline(gpu, "ssao_gtao", _pipelineLayout, _shader);
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (!_ao.SmallActive && !_ao.ContactActive)
            return;
        var graph = context.Graph;
        if (_generation != graph.Generation)
        {
            if (_group != null)
                WGPU.BindGroupRelease(_group);
            _group = GpuHelpers.CreateBindGroup(graph.Gpu, "ssao.bg", _layout,
            [
                GpuHelpers.TextureEntry(0, graph.Texture("depth").View),
                GpuHelpers.TextureEntry(1, graph.Texture("gbuffer.normal").View),
                GpuHelpers.BufferEntry(2, _ao.UniformBuffer, (ulong)sizeof(AoUniforms)),
                GpuHelpers.TextureEntry(3, graph.Texture(Output).View),
                GpuHelpers.TextureEntry(4, graph.Texture(ContactShadowPass.Output).View),
            ]);
            _generation = graph.Generation;
        }
        WGPUPassTimestampWrites* timestamps = null;
        if (context.Timer != null)
            timestamps = context.Timer.Writes(GpuTimer.SsaoBegin, GpuTimer.SsaoEnd);
        if (timestamps == null)
            timestamps = context.SpanWrites();
        var pass = GpuHelpers.BeginComputePass(context.Encoder, "ssao"u8, timestamps);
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
