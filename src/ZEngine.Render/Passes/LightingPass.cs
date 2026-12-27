using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Full-screen pass: reads the G-buffer and depth (group 1, bindings generated from <see cref="GBufferLayout"/>), the
/// D22 small-radius AO texture (<see cref="SsaoPass.Output"/>, group 1 binding = channel count; R = small AO, G = the main light's contact shadow) and the scene group
/// (lights, palette, shadow maps, cookies); group 2 = <see cref="AoUniforms"/>, the creature capsules and their group
/// bounding spheres (<see cref="AoResources"/>), then the rain uniforms and rain map (<see cref="RainResources"/>) and the scene's moisture field (<see cref="MoistureData"/>), then the cluster grid (<see cref="ClusterResources"/>): the light loop walks only the lights of the pixel's cell, then the hatching uniforms (<see cref="HatchResources"/>). Writes the palette-shaded linear display color to <c>hdr</c>.
/// </summary>
public sealed unsafe class LightingPass(SceneResources scene, ShadowResources shadows, GBufferLayout layout, AoResources ao, RainResources rain, ClusterResources cluster, HatchResources hatch)
    : FullscreenPass(scene, shadows, "Lighting", [.. layout.All.Select(channel => new PassInput(channel.Name, channel.SampleType)), new PassInput(SsaoPass.Output, WGPUTextureSampleType.UnfilterableFloat)], Output, OutputFormat, GpuTimer.LightingBegin, GpuTimer.LightingEnd)
{
    public const string Output = "hdr";
    public const WGPUTextureFormat OutputFormat = WGPUTextureFormat.RGBA16Float;

    private WGPUBindGroupLayoutImpl* _aoLayout;
    private WGPUBindGroupImpl* _aoGroup;
    private int _aoGeneration = -1;

    protected override ReadOnlySpan<byte> Label => "lighting"u8;

    protected override string Source(RenderGraph graph) => SourceFor(graph.Layout);

    /// <summary>Sampled textures a shader stage may bind with the device limits the engine asks for (maxSampledTexturesPerShaderStage); the lighting shader's count is listed in docs/架构地图.md.</summary>
    public const int SampledTextureLimit = 16;

    /// <summary>The lighting shader for <paramref name="layout"/> (tests count its texture bindings against <see cref="SampledTextureLimit"/>).</summary>
    public static string SourceFor(GBufferLayout layout) => ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("scene_common.wgsl") + layout.WgslBindings(1) + AoBindings(layout) + ShaderLibrary.Load("ao_common.wgsl") + ShaderLibrary.Load("cluster.wgsl") + ShaderLibrary.Load("wetness.wgsl") + ShaderLibrary.Load("rain_map.wgsl") + ShaderLibrary.Load("moisture.wgsl") + ShaderLibrary.Load("rain.wgsl") + ShaderLibrary.Load("shade_light.wgsl") + ShaderLibrary.Load("transmission.wgsl") + ShaderLibrary.Load("shade_palette.wgsl") + ShaderLibrary.Load("specular.wgsl") + ShaderLibrary.Load("brush_light.wgsl") + ShaderLibrary.Load("hatch.wgsl") + ShaderLibrary.Load("lighting.wgsl");

    /// <summary>The small AO texture after the G-buffer channels in group 1, the AO uniforms and capsules in group 2.</summary>
    private static string AoBindings(GBufferLayout layout) => $"@group(1) @binding({layout.All.Count()}) var ao_small: texture_2d<f32>;\n@group(2) @binding(0) var<uniform> ao: Ao;\n@group(2) @binding(1) var<storage, read> capsules: array<Capsule>;\n@group(2) @binding(2) var<storage, read> capsule_groups: array<CapsuleGroup>;\n@group(2) @binding(3) var<uniform> rain: Rain;\n@group(2) @binding(4) var rain_map: texture_2d_array<f32>;\n@group(2) @binding(5) var moisture_field: texture_3d<f32>;\n@group(2) @binding(6) var moisture_sampler: sampler;\n@group(2) @binding(7) var<uniform> cluster: Cluster;\n@group(2) @binding(8) var<storage, read> cluster_cells: array<vec2u>;\n@group(2) @binding(9) var<storage, read> cluster_items: array<u32>;\n@group(2) @binding(10) var<uniform> moisture: Moisture;\n@group(2) @binding(11) var<uniform> hatch: Hatch;\n";

    protected override WGPUBindGroupLayoutImpl* CreateExtraLayout(GpuDevice gpu)
    {
        var fragment = WGPU.WGPUShaderStage_Fragment;
        _aoLayout = GpuHelpers.CreateBindGroupLayout(gpu, "lighting.ao.bgl",
        [
            GpuHelpers.BufferLayout(0, fragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(1, fragment, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(2, fragment, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(3, fragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.TextureArrayLayout(4, fragment, WGPUTextureSampleType.UnfilterableFloat),
            GpuHelpers.Texture3DLayout(5, fragment),
            GpuHelpers.SamplerLayout(6, fragment),
            GpuHelpers.BufferLayout(7, fragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(8, fragment, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(9, fragment, WGPUBufferBindingType.ReadOnlyStorage),
            GpuHelpers.BufferLayout(10, fragment, WGPUBufferBindingType.Uniform),
            GpuHelpers.BufferLayout(11, fragment, WGPUBufferBindingType.Uniform),
        ]);
        return _aoLayout;
    }

    protected override WGPUBindGroupImpl* ExtraGroup(RenderGraph graph)
    {
        if (_aoGroup != null && _aoGeneration == ao.Generation)
            return _aoGroup;
        if (_aoGroup != null)
            WGPU.BindGroupRelease(_aoGroup);
        _aoGroup = GpuHelpers.CreateBindGroup(graph.Gpu, "lighting.ao.bg", _aoLayout,
        [
            GpuHelpers.BufferEntry(0, ao.UniformBuffer, (ulong)sizeof(AoUniforms)),
            GpuHelpers.BufferEntry(1, ao.CapsuleBuffer, ao.CapsuleBufferSize),
            GpuHelpers.BufferEntry(2, ao.GroupBuffer, ao.GroupBufferSize),
            GpuHelpers.BufferEntry(3, rain.UniformBuffer, (ulong)sizeof(RainUniforms)),
            GpuHelpers.TextureEntry(4, rain.Texture.View),
            GpuHelpers.TextureEntry(5, Scene.MoistureView),
            GpuHelpers.SamplerEntry(6, Scene.MoistureSampler),
            GpuHelpers.BufferEntry(7, cluster.UniformBuffer, (ulong)sizeof(ClusterUniforms)),
            GpuHelpers.BufferEntry(8, cluster.CellBuffer, cluster.CellBufferSize),
            GpuHelpers.BufferEntry(9, cluster.ItemBuffer, cluster.ItemBufferSize),
            GpuHelpers.BufferEntry(10, Scene.MoistureBuffer, (ulong)sizeof(GpuMoisture)),
            GpuHelpers.BufferEntry(11, hatch.UniformBuffer, (ulong)sizeof(HatchUniforms)),
        ]);
        _aoGeneration = ao.Generation;
        return _aoGroup;
    }

    public override void Dispose()
    {
        base.Dispose();
        if (_aoGroup != null)
            WGPU.BindGroupRelease(_aoGroup);
        if (_aoLayout != null)
            WGPU.BindGroupLayoutRelease(_aoLayout);
        _aoGroup = null;
        _aoLayout = null;
    }
}
