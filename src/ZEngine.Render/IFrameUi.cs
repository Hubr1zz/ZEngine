using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// The game's own UI (menus), set through <see cref="Renderer.GameUi"/>: one pass over the finished picture. Unlike the tool
/// UI (<see cref="IFrameOverlay"/>) it is part of what the player sees, so screenshots contain it.
/// </summary>
public unsafe interface IFrameUi
{
    /// <summary>False while there is nothing to show; no pass is recorded then.</summary>
    bool IsVisible { get; }

    /// <summary>Records the pass; the target view holds the finished frame (load, do not clear).</summary>
    /// <param name="timestamps">To be given to the pass; null when the frame is not timed.</param>
    void Encode(WGPUCommandEncoderImpl* encoder, RenderTarget target, WGPUPassTimestampWrites* timestamps);
}
