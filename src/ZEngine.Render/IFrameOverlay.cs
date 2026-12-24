using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Extra drawing into the final target at the end of a frame (tool UI), set through <see cref="Renderer.Overlay"/>.
/// It is encoded after the screenshot copy, so captures (F12, F9, --frames) show only the game image.
/// </summary>
public unsafe interface IFrameOverlay
{
    /// <summary>Records the overlay passes; the target view already holds the finished frame (load, do not clear).</summary>
    void Encode(WGPUCommandEncoderImpl* encoder, RenderTarget target);
}
