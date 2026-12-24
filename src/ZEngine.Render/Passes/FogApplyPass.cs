using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Frame step FogApply: the integrated froxel volume over <c>hdr</c> with the fog cap (fog.max); every pixel is fogged
/// (D35), only emissive surfaces of kind sky stay unfogged (fog_apply.wgsl). Before the fog it draws the outline (<see cref="OutlineSettings"/>, group 2). Writes <c>hdr.fog</c>; without fog it copies.
/// </summary>
public sealed unsafe class FogApplyPass(SceneResources scene, ShadowResources shadows, FroxelResources froxels, OutlineResources outline)
    : FullscreenPass(scene, shadows, "FogApply", [new PassInput(LightingPass.Output, WGPUTextureSampleType.UnfilterableFloat), new PassInput("depth", WGPUTextureSampleType.Depth), new PassInput("gbuffer.material", WGPUTextureSampleType.Uint), new PassInput(IntegratedInput, WGPUTextureSampleType.Float, WGPUTextureViewDimension._3D, true)], Output, LightingPass.OutputFormat, GpuTimer.FogApplyBegin, GpuTimer.FogApplyEnd, true)
{
    public const string Output = "hdr.fog";

    private const string IntegratedInput = "froxel.integrated";

    private readonly FroxelResources _froxels = froxels;
    private WGPUBindGroupLayoutImpl* _outlineLayout;
    private WGPUBindGroupImpl* _outlineGroup;

    protected override ReadOnlySpan<byte> Label => "fog_apply"u8;

    protected override string Source(RenderGraph graph) => SceneSource("shade_fog.wgsl", "outline.wgsl", "fog_apply.wgsl");

    protected override int ExternalGeneration => _froxels.Generation;

    protected override WGPUTextureViewImpl* ExternalView(string name) => _froxels.IntegratedView;

    protected override WGPUBindGroupLayoutImpl* CreateExtraLayout(GpuDevice gpu)
    {
        _outlineLayout = GpuHelpers.CreateBindGroupLayout(gpu, "fogapply.outline.bgl", [GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Fragment, WGPUBufferBindingType.Uniform)]);
        return _outlineLayout;
    }

    protected override WGPUBindGroupImpl* ExtraGroup(RenderGraph graph)
    {
        if (_outlineGroup == null)
            _outlineGroup = GpuHelpers.CreateBindGroup(graph.Gpu, "fogapply.outline.bg", _outlineLayout, [GpuHelpers.BufferEntry(0, outline.UniformBuffer, (ulong)sizeof(OutlineUniforms))]);
        return _outlineGroup;
    }

    public override void Dispose()
    {
        base.Dispose();
        if (_outlineGroup != null)
            WGPU.BindGroupRelease(_outlineGroup);
        if (_outlineLayout != null)
            WGPU.BindGroupLayoutRelease(_outlineLayout);
        _outlineGroup = null;
        _outlineLayout = null;
    }
}
