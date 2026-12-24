using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// One full-screen triangle inside a pass made of several native passes (grass sheet, SMAA): shader (vs_main / fs_main),
/// one bind group (group 1 behind the scene's where a scene layout is given), pipeline. The pass begins the native pass and binds the inputs again whenever they are replaced.
/// </summary>
internal sealed unsafe class ScreenStep : IDisposable
{
    private readonly GpuDevice _gpu;
    private readonly string _label;
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _layout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPURenderPipelineImpl* _pipeline;
    private WGPUBindGroupImpl* _group;
    private readonly uint _index;

    public ScreenStep(GpuDevice gpu, string label, string source, ReadOnlySpan<WGPUBindGroupLayoutEntry> layout, ReadOnlySpan<WGPUTextureFormat> colorFormats, in PipelineState state, WGPUBindGroupLayoutImpl* scene = null)
    {
        _gpu = gpu;
        _label = label;
        _index = scene == null ? 0u : 1u;
        _shader = gpu.CreateShader($"{label}.wgsl", source);
        _layout = GpuHelpers.CreateBindGroupLayout(gpu, $"{label}.bgl", layout);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, $"{label}.layout", scene == null ? [(nint)_layout] : [(nint)scene, (nint)_layout]);
        _pipeline = GpuDrivenPipelines.CreateRender(gpu, label, _pipelineLayout, _shader, colorFormats, state);
    }

    public void Bind(ReadOnlySpan<WGPUBindGroupEntry> entries)
    {
        if (_group != null)
            WGPU.BindGroupRelease(_group);
        _group = GpuHelpers.CreateBindGroup(_gpu, $"{_label}.bg", _layout, entries);
    }

    public void Draw(WGPURenderPassEncoderImpl* pass, WGPUBindGroupImpl* scene = null)
    {
        if (scene != null)
            WGPU.RenderPassEncoderSetBindGroup(pass, 0, scene, 0, null);
        WGPU.RenderPassEncoderSetPipeline(pass, _pipeline);
        WGPU.RenderPassEncoderSetBindGroup(pass, _index, _group, 0, null);
        WGPU.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
    }

    public void Dispose()
    {
        if (_group != null)
            WGPU.BindGroupRelease(_group);
        _group = null;
        if (_pipeline != null)
            WGPU.RenderPipelineRelease(_pipeline);
        _pipeline = null;
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        _pipelineLayout = null;
        if (_layout != null)
            WGPU.BindGroupLayoutRelease(_layout);
        _layout = null;
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _shader = null;
    }
}
