using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// The scene bind group (group 0 of scene_common.wgsl) shared by the lighting, froxel, fog-apply and bloom passes:
/// frame, lights, materials, palette + rows, shadow uniforms, local matrices, shadow maps, comparison sampler, cookies,
/// cookie sampler, fog uniforms, probe uniforms + probe textures. Visible to fragment and compute stages. Each pass owns
/// one instance; the group is rebuilt when the graph reallocates or the probe or palette textures are replaced.
/// </summary>
public sealed unsafe class SceneBindings : IDisposable
{
    private readonly SceneResources _scene;
    private readonly ShadowResources _shadows;
    private readonly string _label;
    private WGPUBindGroupImpl* _group;
    private int _generation = -1;
    private int _probeGeneration = -1;
    private int _paletteGeneration = -1;

    public SceneBindings(RenderGraph graph, SceneResources scene, ShadowResources shadows, string label)
    {
        _scene = scene;
        _shadows = shadows;
        _label = label;
        var stages = Visibility;
        Layout = GpuHelpers.CreateBindGroupLayout(graph.Gpu, $"{label}.scene.bgl",
        [
            GpuHelpers.BufferLayout(0, stages, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(1, stages, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(2, stages, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.TextureArrayLayout(3, stages, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.BufferLayout(4, stages, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(5, stages, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(6, stages, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.TextureArrayLayout(7, stages, WGPUTextureSampleType.Depth),
            GpuHelpers.TextureArrayLayout(8, stages, WGPUTextureSampleType.Depth),
            GpuHelpers.SamplerLayout(9, stages, WGPUSamplerBindingType.Comparison),
            GpuHelpers.TextureArrayLayout(10, stages),
            GpuHelpers.SamplerLayout(11, stages),
            GpuHelpers.BufferLayout(12, stages, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(13, stages, WGPUBufferBindingType.Uniform),
            GpuHelpers.Texture3DLayout(14, stages),
            GpuHelpers.Texture3DLayout(16, stages),
        ]);
    }

    /// <summary>Shader stages that see group 0: the full-screen passes and the (stage B) froxel compute passes.</summary>
    public const ulong Visibility = WGPU.WGPUShaderStage_Fragment | WGPU.WGPUShaderStage_Compute;

    /// <summary>Scene graph resources this group reads (for <see cref="IRenderPass.Reads"/>).</summary>
    public static string[] Reads => [ShadowResources.CascadeResource, ShadowResources.LocalResource];

    public WGPUBindGroupLayoutImpl* Layout { get; private set; }

    /// <summary>The bind group for this frame (rebuilt after the graph reallocated textures).</summary>
    public WGPUBindGroupImpl* Group(RenderGraph graph)
    {
        var probes = _scene.Probes;
        if (_generation == graph.Generation && _probeGeneration == probes.Generation && _paletteGeneration == _scene.Palette.Generation)
            return _group;
        if (_group != null)
            WGPU.BindGroupRelease(_group);
        _group = GpuHelpers.CreateBindGroup(graph.Gpu, $"{_label}.scene.bg", Layout,
        [
            GpuHelpers.BufferEntry(0, _scene.FrameBuffer, (ulong)sizeof(FrameUniforms)),
            GpuHelpers.BufferEntry(1, _scene.LightBuffer, _scene.LightBufferSize),
            GpuHelpers.BufferEntry(2, _scene.MaterialBuffer, _scene.MaterialBufferSize),
            GpuHelpers.TextureEntry(3, _scene.Palette.View),
            GpuHelpers.BufferEntry(4, _scene.Palette.RowBuffer, _scene.Palette.RowBufferSize),
            GpuHelpers.BufferEntry(5, _shadows.UniformBuffer, (ulong)sizeof(ShadowUniforms)),
            GpuHelpers.BufferEntry(6, _shadows.LocalMatrixBuffer, _shadows.LocalMatrixBufferSize),
            GpuHelpers.TextureEntry(7, graph.Texture(ShadowResources.CascadeResource).View),
            GpuHelpers.TextureEntry(8, graph.Texture(ShadowResources.LocalResource).View),
            GpuHelpers.SamplerEntry(9, _shadows.CompareSampler),
            GpuHelpers.TextureEntry(10, _shadows.CookieTexture.View),
            GpuHelpers.SamplerEntry(11, _shadows.CookieSampler),
            GpuHelpers.BufferEntry(12, _scene.FogBuffer, (ulong)sizeof(FogUniforms)),
            GpuHelpers.BufferEntry(13, probes.UniformBuffer, (ulong)sizeof(ProbeUniforms)),
            GpuHelpers.TextureEntry(14, probes.Sh.View),
            GpuHelpers.TextureEntry(16, probes.Aux.View),
        ]);
        _generation = graph.Generation;
        _probeGeneration = probes.Generation;
        _paletteGeneration = _scene.Palette.Generation;
        return _group;
    }

    public void Dispose()
    {
        if (_group != null)
            WGPU.BindGroupRelease(_group);
        if (Layout != null)
            WGPU.BindGroupLayoutRelease(Layout);
        _group = null;
        Layout = null;
    }
}
