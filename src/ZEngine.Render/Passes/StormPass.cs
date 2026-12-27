using System.Numerics;
using System.Runtime.InteropServices;
using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>WGSL <c>Storm</c> (storm.wgsl).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct StormUniforms
{
    public float Amount, Smear, Haze, Spray;
    public Vector3 Color;
    public float Darken;
    public float Time, Pad0, Pad1, Pad2;
}

/// <summary>Storm of the current frame, written by the renderer (rain.storm x the rain; off in debug views).</summary>
public sealed class StormState
{
    public StormUniforms Values;

    public bool Enabled => Values.Amount > 0f;
}

/// <summary>
/// Heavy rain over the finished picture (storm.wgsl, docs/雨淋潮湿.md 第 13 节): the engine's own pass at
/// <see cref="RenderStage.AfterTaa"/> behind SMAA, so that TAA does not wash out the strips. Without a storm it does
/// nothing and asks for no copy of the picture.
/// </summary>
public sealed unsafe class StormPass(SceneResources scene, RainResources rain, StormState state) : IRenderPass, ISceneColorReader
{
    /// <summary>Seconds after which the clock of the storm starts over: its hashes lose precision with large numbers.</summary>
    public const float TimePeriod = 3600f;

    private ScreenStep? _step;
    private WGPUSamplerImpl* _sampler;
    private WGPUBufferImpl* _uniforms;
    private int _generation = -1;

    public string Name => "Storm";
    public IReadOnlyList<string> Reads => [RenderStages.SceneColor, RenderStages.Depth];
    public IReadOnlyList<string> Writes => [TaaPass.Output];
    public bool NeedsSceneColor => state.Enabled;

    public void Setup(RenderGraph graph)
    {
        var gpu = graph.Gpu;
        var fragment = WGPU.WGPUShaderStage_Fragment;
        _uniforms = gpu.CreateBuffer("storm.uniforms", (ulong)sizeof(StormUniforms), WGPU.WGPUBufferUsage_Uniform | WGPU.WGPUBufferUsage_CopyDst);
        _sampler = GpuHelpers.CreateSampler(gpu, "storm.linear_clamp"u8, WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest);
        _step = new ScreenStep(gpu, "storm", ShaderLibrary.Load("common.wgsl") + ShaderLibrary.Load("rain_map.wgsl") + ShaderLibrary.Load("storm.wgsl"), [GpuHelpers.TextureLayout(0, fragment, WGPUTextureSampleType.Float), GpuHelpers.SamplerLayout(1, fragment), GpuHelpers.TextureLayout(2, fragment, WGPUTextureSampleType.Depth), GpuHelpers.BufferLayout(3, fragment, WGPUBufferBindingType.Uniform), GpuHelpers.BufferLayout(4, fragment, WGPUBufferBindingType.Uniform), GpuHelpers.TextureArrayLayout(5, fragment, WGPUTextureSampleType.UnfilterableFloat), GpuHelpers.BufferLayout(6, fragment, WGPUBufferBindingType.Uniform)], [TaaPass.OutputFormat], new PipelineState("fs_main", WGPUTextureFormat.Undefined));
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        if (!state.Enabled)
            return;
        var graph = context.Graph;
        if (_generation != graph.Generation)
        {
            _step!.Bind([GpuHelpers.TextureEntry(0, graph.Texture(RenderStages.SceneColor).View), GpuHelpers.SamplerEntry(1, _sampler), GpuHelpers.TextureEntry(2, graph.Texture(RenderStages.Depth).View), GpuHelpers.BufferEntry(3, scene.FrameBuffer, (ulong)sizeof(FrameUniforms)), GpuHelpers.BufferEntry(4, rain.UniformBuffer, (ulong)sizeof(RainUniforms)), GpuHelpers.TextureEntry(5, rain.Texture.View), GpuHelpers.BufferEntry(6, _uniforms, (ulong)sizeof(StormUniforms))]);
            _generation = graph.Generation;
        }
        graph.Gpu.Write(_uniforms, state.Values);
        var pass = GpuHelpers.BeginPass(context.Encoder, "storm"u8, [GpuHelpers.ClearAttachment(graph.Texture(TaaPass.Output).View, default)], null, context.SpanWrites());
        _step!.Draw(pass);
        GpuHelpers.EndPass(pass);
    }

    public void Dispose()
    {
        _step?.Dispose();
        if (_sampler != null)
            WGPU.SamplerRelease(_sampler);
        if (_uniforms != null)
            WGPU.BufferRelease(_uniforms);
        _sampler = null;
        _uniforms = null;
    }
}

/// <summary>The engine's own after-TAA feature: <see cref="StormPass"/>, ahead of the game's screen effects.</summary>
internal sealed class StormFeature(StormState state) : IRenderFeature
{
    public string Name => "storm";

    public void AddPasses(RenderFeatureContext context) => context.Add(RenderStage.AfterTaa, () => new StormPass(context.Scene, context.Rain, state));
}
