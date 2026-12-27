using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// The three places of the frame where a render feature may add passes. The engine's own passes keep their order around
/// them: ... Lighting -> Froxel -> FogApply -> [Forward] -> [BeforeTaa] -> Taa -> [AfterTaa] -> Bloom -> Present.
/// </summary>
public enum RenderStage
{
    /// <summary>
    /// Forward drawing over the lit and fogged picture (D32): water, refraction, mesh effects, particles. Color is
    /// <see cref="FogApplyPass.Output"/>; depth is tested and by default not written; objects fog themselves (shade_fog.wgsl).
    /// </summary>
    Forward,

    /// <summary>Screen effects on <see cref="FogApplyPass.Output"/> that TAA should still resolve.</summary>
    BeforeTaa,

    /// <summary>Screen effects on <see cref="TaaPass.Output"/> after TAA; bloom and present read the result.</summary>
    AfterTaa,
}

/// <summary>Graph resources a feature pass names in <see cref="IRenderPass.Reads"/> and <see cref="IRenderPass.Writes"/>.</summary>
public static class RenderStages
{
    /// <summary>
    /// Copy of the stage's color, for passes that read the picture they draw over (refraction, distortion, a screen effect
    /// that rewrites every pixel). Made once per stage, right before the first pass of the stage that reads it, and only
    /// on frames one of the readers draws (<see cref="ISceneColorReader"/>); so it holds what the passes ahead of that
    /// reader drew. Without a reader the texture does not exist.
    /// </summary>
    public const string SceneColor = "hdr.scene";

    /// <summary>Hardware depth (jittered projection while TAA is on).</summary>
    public const string Depth = "depth";

    /// <summary>xyz = world normal of the opaque surface, w = texture AO.</summary>
    public const string Normal = "gbuffer.normal";

    /// <summary>Screen motion uv_now - uv_prev read by TAA; an optional output of forward passes that cover large areas.</summary>
    public const string Motion = "gbuffer.motion";

    /// <summary>Format of every stage's color and of <see cref="SceneColor"/>.</summary>
    public const WGPUTextureFormat ColorFormat = LightingPass.OutputFormat;

    /// <summary>The color texture the passes of <paramref name="stage"/> draw into.</summary>
    public static string Color(RenderStage stage)
    {
        if (stage == RenderStage.AfterTaa)
            return TaaPass.Output;
        return FogApplyPass.Output;
    }
}

/// <summary>
/// A game's (or the engine's own) addition to the frame: passes at the three <see cref="RenderStage"/> places. The list
/// of features is given to the <see cref="Renderer"/> when it is built; the same feature object may serve several
/// renderers, so GPU objects belong to the passes (or to <see cref="RenderFeatureContext.Own"/>), not to the feature.
/// </summary>
public interface IRenderFeature
{
    /// <summary>Name for logs and error messages.</summary>
    string Name { get; }

    /// <summary>Called once while a renderer is built: adds the feature's passes through <paramref name="context"/>.</summary>
    void AddPasses(RenderFeatureContext context);
}

/// <summary>
/// Optional on a pass that reads <see cref="RenderStages.SceneColor"/>: lets it say it draws nothing this frame, so no
/// copy is made on its account. A reader without this interface counts as drawing every frame.
/// </summary>
public interface ISceneColorReader
{
    /// <summary>Asked each frame before the pass runs.</summary>
    bool NeedsSceneColor { get; }
}

/// <summary>
/// What a feature gets while the renderer is built: the shared GPU state its passes bind (scene group, shadow maps, fog
/// volume) and <see cref="Add(RenderStage, Func{IRenderPass})"/>. The passes go through the same resource declaration,
/// setup check, GPU timing (<see cref="PassContext.SpanWrites"/>) and hot reload as the engine's own.
/// </summary>
public sealed class RenderFeatureContext
{
    private readonly RenderGraph _graph;
    private readonly List<(PendingPass Pass, bool Timed)>[] _stages = [[], [], []];
    private readonly List<IDisposable> _owned;

    internal RenderFeatureContext(RenderGraph graph, SceneResources scene, ShadowResources shadows, FroxelResources froxels, GpuDrivenResources gpuDriven, RainResources rain, ClusterResources cluster, RenderClock clock, TextWriter log, List<IDisposable> owned)
    {
        _graph = graph;
        _owned = owned;
        Scene = scene;
        Shadows = shadows;
        Froxels = froxels;
        GpuDriven = gpuDriven;
        Rain = rain;
        Cluster = cluster;
        Clock = clock;
        Log = log;
    }

    public GpuDevice Gpu => _graph.Gpu;

    public GBufferLayout Layout => _graph.Layout;

    /// <summary>The scene's GPU copy; with <see cref="Shadows"/> it makes the scene bind group (<see cref="SceneBindings"/>).</summary>
    public SceneResources Scene { get; }

    public ShadowResources Shadows { get; }

    /// <summary>The fog volume forward objects sample to fog themselves (<see cref="FroxelResources.IntegratedView"/>, shade_fog.wgsl).</summary>
    public FroxelResources Froxels { get; }

    /// <summary>The clock wind, particles and water run on.</summary>
    public RenderClock Clock { get; }

    public TextWriter Log { get; }

    internal GpuDrivenResources GpuDriven { get; }

    internal RainResources Rain { get; }

    /// <summary>The cluster grid of the main view: which lights a forward object walks (cluster.wgsl).</summary>
    internal ClusterResources Cluster { get; }

    /// <summary>False while the engine's own features register: their passes write the timers they always had.</summary>
    internal bool Timed { get; set; } = true;

    /// <summary>
    /// Adds a pass at <paramref name="stage"/>, after the passes added there before (the engine's own come first). The
    /// factory runs now and again whenever hot reload rebuilds the pass.
    /// </summary>
    public void Add(RenderStage stage, Func<IRenderPass> factory) => _stages[(int)stage].Add((_graph.Create(factory), Timed));

    /// <summary>Adds a pass that keeps state hot reload must not throw away (its shader edits then need a restart).</summary>
    public void Add(RenderStage stage, IRenderPass pass) => _stages[(int)stage].Add((_graph.Hold(pass), Timed));

    /// <summary>Declares a target-sized texture of the feature's own (<see cref="RenderGraph.Declare"/>).</summary>
    public void Declare(string name, WGPUTextureFormat format, int divisor = 1) => _graph.Declare(name, format, divisor);

    /// <summary>Hands the renderer something the feature's passes share; it is disposed with the renderer, after the passes.</summary>
    public void Own(IDisposable resource) => _owned.Add(resource);

    /// <summary>
    /// Appends the passes collected for <paramref name="stage"/> to the graph, with the scene color copy ahead of the
    /// first one that reads it.
    /// </summary>
    internal void Place(RenderStage stage)
    {
        List<int>? readers = null;
        foreach (var (pending, timed) in _stages[(int)stage])
        {
            var pass = pending.Pass;
            if (pass.Writes.Contains(RenderStages.SceneColor))
                throw new InvalidOperationException($"render feature pass '{pass.Name}' writes '{RenderStages.SceneColor}': only the renderer's copy does");
            if (pass.Reads.Contains(RenderStages.SceneColor))
            {
                readers ??= AddCopy(stage);
                readers.Add(_graph.Passes.Count);
            }
            _graph.Place(pending, timed);
        }
    }

    private List<int> AddCopy(RenderStage stage)
    {
        var readers = new List<int>();
        _graph.DeclareCopy(RenderStages.SceneColor, RenderStages.ColorFormat);
        _graph.Add(() => new SceneColorCopyPass(stage, readers));
        return readers;
    }
}
