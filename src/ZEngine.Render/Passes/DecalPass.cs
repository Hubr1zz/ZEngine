using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Projected box decals of the scene dressing (<see cref="Scene.Decals"/>, decal.wgsl), clustered: one full-screen
/// triangle reads depth, gbuffer.normal and gbuffer.material, finds the pixel's cell in the <see cref="ClusterGrid"/> the
/// lights also use and walks only that cell's decals. Group 2 = the decal parameters (storage buffer), the one decal atlas
/// with its sampler, and the cluster uniform, cell table and item list (<see cref="ClusterResources"/>). Writes the
/// strongest channel weights into gbuffer.decal, which the lighting pass turns into D21 secondary-row blends
/// (decal.row_r/g/b) and darkening (decal.dark_strength). The channel is not part of the geometry MRT, which stays within
/// the 32 bytes per sample limit.
/// </summary>
public sealed unsafe class DecalPass(SceneResources scene, ShadowResources shadows, ClusterResources cluster, WGPUTextureFormat format)
    : FullscreenPass(scene, shadows, "Decal", [new PassInput("depth", WGPUTextureSampleType.Depth), new PassInput("gbuffer.normal", WGPUTextureSampleType.UnfilterableFloat), new PassInput("gbuffer.material", WGPUTextureSampleType.Uint)], Channel, format, GpuTimer.DecalBegin, GpuTimer.DecalEnd)
{
    public const string Channel = "gbuffer.decal";

    private WGPUBindGroupLayoutImpl* _layout;
    private WGPUBindGroupImpl* _group;
    private WGPUSamplerImpl* _sampler;
    private int _generation = -1;

    protected override ReadOnlySpan<byte> Label => "decal"u8;

    protected override string Source(RenderGraph graph) => SceneSource("cluster.wgsl", "decal.wgsl");

    protected override WGPUBindGroupLayoutImpl* CreateExtraLayout(GpuDevice gpu)
    {
        var fragment = WGPU.WGPUShaderStage_Fragment;
        _layout = GpuHelpers.CreateBindGroupLayout(gpu, "decal.bgl",
        [
            GpuHelpers.BufferLayout(0, fragment, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.TextureLayout(1, fragment, WGPUTextureSampleType.Float),
            GpuHelpers.SamplerLayout(2, fragment),
            GpuHelpers.BufferLayout(3, fragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(4, fragment, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(5, fragment, WGPUBufferBindingType.ReadOnlyStorage),
        ]);
        _sampler = GpuHelpers.CreateSampler(gpu, "decal.sampler"u8, WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Linear, anisotropy: 4);
        return _layout;
    }

    protected override WGPUBindGroupImpl* ExtraGroup(RenderGraph graph)
    {
        if (_group != null && _generation == graph.Generation)
            return _group;
        if (_group != null)
            WGPU.BindGroupRelease(_group);
        _generation = graph.Generation;
        _group = GpuHelpers.CreateBindGroup(graph.Gpu, "decal.bg", _layout,
        [
            GpuHelpers.BufferEntry(0, Scene.DecalBuffer, Scene.DecalBufferSize),
            GpuHelpers.TextureEntry(1, Scene.DecalAtlasView),
            GpuHelpers.SamplerEntry(2, _sampler),
            GpuHelpers.BufferEntry(3, cluster.UniformBuffer, (ulong)sizeof(ClusterUniforms)),
            GpuHelpers.BufferEntry(4, cluster.CellBuffer, cluster.CellBufferSize),
            GpuHelpers.BufferEntry(5, cluster.ItemBuffer, cluster.ItemBufferSize),
        ]);
        return _group;
    }

    public override void Dispose()
    {
        base.Dispose();
        if (_group != null)
            WGPU.BindGroupRelease(_group);
        if (_sampler != null)
            WGPU.SamplerRelease(_sampler);
        if (_layout != null)
            WGPU.BindGroupLayoutRelease(_layout);
        _group = null;
        _sampler = null;
        _layout = null;
    }
}
