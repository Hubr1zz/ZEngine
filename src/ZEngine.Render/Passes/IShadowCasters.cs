using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Extra shadow casters that <see cref="ShadowPass"/> draws inside its own render pass of every shadow layer, after the
/// mesh casters. One render pass per layer matters: a second pass on the same array texture makes the GPU drain between
/// the passes (S5 measured about 0.25 ms over 10 layers). The owner disposes the source; ShadowPass only calls it.
/// </summary>
public unsafe interface IShadowCasters
{
    /// <summary>Creates pipelines and bind groups (called from <see cref="ShadowPass.Setup"/>).</summary>
    void Setup(RenderGraph graph);

    /// <summary>Applies shadow.bias_const / bias_slope (called every frame from <see cref="ShadowPass.Configure"/>; rebuild only on change).</summary>
    void Configure(int biasConst, float biasSlope);

    /// <summary>Draws into the open render pass of shadow view <paramref name="view"/> (index into the frame's views and view slots).</summary>
    void Draw(WGPURenderPassEncoderImpl* pass, int view);
}
