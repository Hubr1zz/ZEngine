using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>Per-frame data handed to every pass.</summary>
public readonly unsafe struct PassContext(RenderGraph graph, WGPUCommandEncoderImpl* encoder, WGPUTextureViewImpl* targetView, GpuTimer? timer, int pass = -1)
{
    /// <summary>GPU timestamp queries for this frame, or null when timing is off.</summary>
    public GpuTimer? Timer { get; } = timer;

    public RenderGraph Graph { get; } = graph;

    public WGPUCommandEncoderImpl* Encoder { get; } = encoder;

    /// <summary>View of the final render target (resource <see cref="RenderGraph.Target"/>).</summary>
    public WGPUTextureViewImpl* TargetView { get; } = targetView;

    /// <summary>
    /// Timestamp writes that time the running pass as a GPU span of its own (the passes of render features; results in
    /// <see cref="RenderGraph.PassSpans"/>). A pass made of several native passes begins on the first and ends on the
    /// last. Null while timing is off or the pass has no span.
    /// </summary>
    public WGPUPassTimestampWrites* SpanWrites(bool begin = true, bool end = true) => Graph.SpanWrites(pass, begin, end);
}

/// <summary>A step of the frame. Declares the named resources it reads and writes; the graph validates the order.</summary>
public interface IRenderPass : IDisposable
{
    string Name { get; }

    IReadOnlyList<string> Reads { get; }

    IReadOnlyList<string> Writes { get; }

    /// <summary>Creates pipelines. Called once after the graph validated the pass order.</summary>
    void Setup(RenderGraph graph);

    void Execute(in PassContext context);
}
