using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Copies the color of a <see cref="RenderStage"/> into <see cref="RenderStages.SceneColor"/> for the feature passes of
/// that stage that read the picture they draw over (D32). It sits right before the first of them and copies only on
/// frames one of them draws (<see cref="ISceneColorReader"/>). The renderer adds it only when a pass declares the read,
/// so without such a pass there is neither the copy nor the texture. A texture copy, not a draw: it has no GPU span of
/// its own.
/// </summary>
public sealed unsafe class SceneColorCopyPass : IRenderPass
{
    private readonly string _source;
    private readonly string[] _reads;
    private readonly List<int> _readers;

    /// <param name="readers">Graph indices of the stage's passes that read the copy; filled after this pass is created.</param>
    public SceneColorCopyPass(RenderStage stage, List<int> readers)
    {
        _source = RenderStages.Color(stage);
        _reads = [_source];
        _readers = readers;
        Name = $"SceneColorCopy.{stage}";
    }

    public string Name { get; }

    public IReadOnlyList<string> Reads => _reads;

    public IReadOnlyList<string> Writes => [RenderStages.SceneColor];

    /// <summary>Frames this pass copied since it was created.</summary>
    public int Copies { get; private set; }

    public void Setup(RenderGraph graph)
    {
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(in PassContext context)
    {
        var graph = context.Graph;
        if (!AnyReaderDraws(graph))
            return;
        var from = graph.Texture(_source);
        var source = new WGPUTexelCopyTextureInfo { texture = from.Texture, aspect = WGPUTextureAspect.All };
        var destination = new WGPUTexelCopyTextureInfo { texture = graph.Texture(RenderStages.SceneColor).Texture, aspect = WGPUTextureAspect.All };
        var size = new WGPUExtent3D { width = (uint)from.Width, height = (uint)from.Height, depthOrArrayLayers = 1 };
        WGPU.CommandEncoderCopyTextureToTexture(context.Encoder, &source, &destination, &size);
        Copies++;
    }

    private bool AnyReaderDraws(RenderGraph graph)
    {
        for (var i = 0; i < _readers.Count; i++)
        {
            if (graph.Passes[_readers[i]] is not ISceneColorReader reader || reader.NeedsSceneColor)
                return true;
        }
        return false;
    }

    public void Dispose()
    {
    }
}
