using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// The moving part of a streamed world (<see cref="Scene.Streamed"/>): decides what is drawn and hands it to the GPU in
/// portions. Implemented outside the renderer (ZEngine.Streaming); always called on the render thread.
/// </summary>
public interface IStreamedScene
{
    /// <summary>Bounds of everything that can ever be drawn (far plane, shadow cascades).</summary>
    (Vector3 Min, Vector3 Max) Bounds { get; }

    /// <summary>Called before every frame: uploads what is ready, within the caller's own limit per frame, and sets <see cref="StreamedGeometry.Visible"/>.</summary>
    void Update(StreamedGeometry target, CameraPose camera);

    /// <summary>The renderer goes away: dispose everything made with <paramref name="target"/>.</summary>
    void Release(StreamedGeometry target);
}
