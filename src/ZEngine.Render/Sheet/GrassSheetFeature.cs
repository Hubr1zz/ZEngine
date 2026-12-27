namespace ZEngine.Render;

/// <summary>
/// The engine's own forward feature for the grass sheet (docs/草浪.md): <see cref="GrassSheetFieldPass"/>,
/// <see cref="GrassSheetBladesPass"/> and <see cref="GrassSheetDrawPass"/> at <see cref="RenderStage.Forward"/>, ahead of
/// water and particles. Only added for a scene with a <see cref="GrassSheetComponent"/>.
/// </summary>
internal sealed class GrassSheetFeature(GrassSheetResources resources, ClusterResources cluster) : IRenderFeature
{
    public string Name => "grass_sheet";

    public void AddPasses(RenderFeatureContext context)
    {
        context.Own(resources);
        context.Add(RenderStage.Forward, () => new GrassSheetFieldPass(resources));
        context.Add(RenderStage.Forward, () => new GrassSheetBladesPass(resources));
        context.Add(RenderStage.Forward, () => new GrassSheetDrawPass(resources, context.Scene, context.Shadows, context.Froxels, cluster));
    }
}
