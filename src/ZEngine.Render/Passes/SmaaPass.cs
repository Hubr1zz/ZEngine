using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// SMAA 1x, preset High (smaa_*.wgsl; Jimenez et al. 2013), the engine's own first pass at
/// <see cref="RenderStage.AfterTaa"/>: smooths the edges of the finished picture <c>hdr.taa</c> in place, whatever drew
/// them. On with smaa.enabled = 1; meant for scenes without TAA (with it the picture is smooth already). Its textures
/// exist only from the first frame it runs.
/// </summary>
public sealed unsafe class SmaaPass(SmaaState state) : IRenderPass
{
    private const string Color = TaaPass.Output;
    private ScreenStep? _edges;
    private ScreenStep? _weights;
    private ScreenStep? _blend;
    private WGPUSamplerImpl* _sampler;
    private GpuTexture? _areaTable;
    private GpuTexture? _searchTable;
    private GpuTexture? _picture;
    private GpuTexture? _edgeTexture;
    private GpuTexture? _weightTexture;
    private int _generation = -1;

    public string Name => "Smaa";

    public IReadOnlyList<string> Reads => [Color];

    public IReadOnlyList<string> Writes => [Color];

    public void Setup(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        var fragment = WGPU.WGPUShaderStage_Fragment;
        var common = ShaderLibrary.Load("smaa_common.wgsl");
        var state = new PipelineState("fs_main", WGPUTextureFormat.Undefined);
        _edges = new ScreenStep(gpu, "smaa_edges", common + ShaderLibrary.Load("smaa_edges.wgsl"), [Texture(0)], [WGPUTextureFormat.RG8Unorm], state);
        _weights = new ScreenStep(gpu, "smaa_weights", common + ShaderLibrary.Load("smaa_weights.wgsl"), [Texture(0), Texture(1), Texture(2), GpuHelpers.SamplerLayout(3, fragment)], [WGPUTextureFormat.RGBA8Unorm], state);
        _blend = new ScreenStep(gpu, "smaa_blend", common + ShaderLibrary.Load("smaa_blend.wgsl"), [Texture(0), Texture(1), GpuHelpers.SamplerLayout(2, fragment)], [TaaPass.OutputFormat], state);
    }

    private static WGPUBindGroupLayoutEntry Texture(uint binding) => GpuHelpers.TextureLayout(binding, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.Float);

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (!state.Enabled)
            return;
        var graph = context.Graph;
        if (_generation != graph.Generation)
            Rebuild(graph);
        var color = graph.Texture(Color);
        var source = new WGPUTexelCopyTextureInfo { texture = color.Texture, aspect = WGPUTextureAspect.All };
        var destination = new WGPUTexelCopyTextureInfo { texture = _picture!.Texture, aspect = WGPUTextureAspect.All };
        var size = new WGPUExtent3D { width = (uint)color.Width, height = (uint)color.Height, depthOrArrayLayers = 1 };
        WGPU.CommandEncoderCopyTextureToTexture(context.Encoder, &source, &destination, &size);

        var pass = GpuHelpers.BeginPass(context.Encoder, "smaa_edges"u8, [GpuHelpers.ClearAttachment(_edgeTexture!.View, default)], null, context.SpanWrites(true, false));
        _edges!.Draw(pass);
        GpuHelpers.EndPass(pass);
        pass = GpuHelpers.BeginPass(context.Encoder, "smaa_weights"u8, [GpuHelpers.ClearAttachment(_weightTexture!.View, default)], null);
        _weights!.Draw(pass);
        GpuHelpers.EndPass(pass);
        pass = GpuHelpers.BeginPass(context.Encoder, "smaa_blend"u8, [GpuHelpers.ClearAttachment(color.View, default)], null, context.SpanWrites(false, true));
        _blend!.Draw(pass);
        GpuHelpers.EndPass(pass);
    }

    private void Rebuild(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        if (_areaTable == null)
        {
            _areaTable = LoadTable(gpu, "smaa_area.png");
            _searchTable = LoadTable(gpu, "smaa_search.png");
            _sampler = GpuHelpers.CreateSampler(gpu, "smaa.linear_clamp"u8, WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest);
        }
        ReleaseTargets();
        var target = WGPU.WGPUTextureUsage_RenderAttachment | WGPU.WGPUTextureUsage_TextureBinding;
        _picture = new GpuTexture(gpu, "smaa.picture", graph.Width, graph.Height, TaaPass.OutputFormat, WGPU.WGPUTextureUsage_CopyDst | WGPU.WGPUTextureUsage_TextureBinding);
        _edgeTexture = new GpuTexture(gpu, "smaa.edges", graph.Width, graph.Height, WGPUTextureFormat.RG8Unorm, target);
        _weightTexture = new GpuTexture(gpu, "smaa.weights", graph.Width, graph.Height, WGPUTextureFormat.RGBA8Unorm, target);
        _edges!.Bind([GpuHelpers.TextureEntry(0, _picture.View)]);
        _weights!.Bind([GpuHelpers.TextureEntry(0, _edgeTexture.View), GpuHelpers.TextureEntry(1, _areaTable.View), GpuHelpers.TextureEntry(2, _searchTable!.View), GpuHelpers.SamplerEntry(3, _sampler)]);
        _blend!.Bind([GpuHelpers.TextureEntry(0, _picture.View), GpuHelpers.TextureEntry(1, _weightTexture.View), GpuHelpers.SamplerEntry(2, _sampler)]);
        _generation = graph.Generation;
    }

    /// <summary>One of SMAA's precomputed tables (Textures/, first row = v 0).</summary>
    private static GpuTexture LoadTable(GpuDevice gpu, string file)
    {
        using var stream = typeof(SmaaPass).Assembly.GetManifestResourceStream($"ZEngine.Render.Textures.{file}") ?? throw new FileNotFoundException($"embedded texture '{file}' not found");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        var image = TextureImage.Decode(file, bytes.ToArray(), false);
        var texture = new GpuTexture(gpu, file, image.Width, image.Height, WGPUTextureFormat.RGBA8Unorm, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopyDst);
        texture.Upload(gpu, 0, 0, image.Mips[0], image.Width, image.Height);
        return texture;
    }

    private void ReleaseTargets()
    {
        _picture?.Dispose();
        _edgeTexture?.Dispose();
        _weightTexture?.Dispose();
        _picture = _edgeTexture = _weightTexture = null;
    }

    public void Dispose()
    {
        ReleaseTargets();
        _edges?.Dispose();
        _weights?.Dispose();
        _blend?.Dispose();
        _areaTable?.Dispose();
        _searchTable?.Dispose();
        if (_sampler != null)
            WGPU.SamplerRelease(_sampler);
        _sampler = null;
    }
}

/// <summary>SMAA switch of the current frame, written by the renderer (smaa.enabled; off in debug views).</summary>
public sealed class SmaaState
{
    public bool Enabled { get; set; }
}

/// <summary>The engine's own after-TAA feature: <see cref="SmaaPass"/>, ahead of the game's screen effects.</summary>
internal sealed class SmaaFeature(SmaaState state) : IRenderFeature
{
    public string Name => "smaa";

    public void AddPasses(RenderFeatureContext context) => context.Add(RenderStage.AfterTaa, () => new SmaaPass(state));
}
