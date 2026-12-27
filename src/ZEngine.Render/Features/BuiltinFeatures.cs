namespace ZEngine.Render;

/// <summary>
/// The engine's own forward feature for the S5 shallow water (D32): <see cref="WaterPass"/> at
/// <see cref="RenderStage.Forward"/>, ahead of everything else there. Added by every renderer; without water in the
/// scene the pass does nothing.
/// </summary>
internal sealed class WaterFeature : IRenderFeature
{
    public string Name => "water";

    public void AddPasses(RenderFeatureContext context) => context.Add(RenderStage.Forward, () => new WaterPass(context.GpuDriven, context.Scene, context.Shadows, context.Froxels, context.Rain, context.Cluster, context.Layout));
}

/// <summary>
/// The engine's own forward feature for the D23 particles: <see cref="ParticlePass"/> at <see cref="RenderStage.Forward"/>,
/// after the water. The pass owns its pools and generated shaders, so it is added as an instance (hot reload of its
/// shaders needs a restart); <see cref="Pass"/> is what the renderer throttles and replaces with the scene.
/// </summary>
internal sealed class ParticleFeature : IRenderFeature
{
    public string Name => "particles";

    public ParticlePass? Pass { get; private set; }

    public void AddPasses(RenderFeatureContext context)
    {
        Pass = new ParticlePass(context.Scene, context.Shadows, context.Froxels, context.Rain, context.Clock);
        context.Add(RenderStage.Forward, Pass);
    }
}
