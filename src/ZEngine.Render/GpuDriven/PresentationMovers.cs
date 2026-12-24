using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// Presentation movers of the frame (S5): spheres (xyz centre, w radius) that push grass aside and displace water. Either
/// the scene's scripted movers (<see cref="Scene.Movers"/>, positioned at the render clock, their ball meshes moved along)
/// or, once a host calls <see cref="Set"/>, the host's movers. The first one is the player the grass window follows.
/// Presentation only (D10): nothing here feeds the simulation.
/// </summary>
public sealed class PresentationMovers
{
    public const int Max = 4;

    private readonly Vector4[] _movers = new Vector4[Max];
    private int _hostCount = -1;

    /// <summary>Active movers this frame.</summary>
    public int Count { get; private set; }

    public Vector4 this[int index] => _movers[index];

    /// <summary>Host movers (at most <see cref="Max"/>) replacing the scripted ones from the next frame; empty = none.</summary>
    public void Set(ReadOnlySpan<Vector4> movers)
    {
        _hostCount = Math.Min(movers.Length, Max);
        movers[.._hostCount].CopyTo(_movers);
    }

    /// <summary>Positions the scripted movers at <paramref name="seconds"/> and moves their meshes; allocation-free.</summary>
    public void Update(SceneResources scene, float seconds)
    {
        if (_hostCount >= 0)
        {
            Count = _hostCount;
            return;
        }
        var scripted = scene.Scene.Movers;
        Count = Math.Min(scripted.Count, Max);
        for (var i = 0; i < scripted.Count; i++)
        {
            var mover = scripted[i];
            var position = mover.PositionAt(seconds, scene.Scene.Field);
            scene.SetInstanceTransform(mover.Instance, Matrix4x4.CreateScale(mover.Radius) * Matrix4x4.CreateTranslation(position));
            if (i < Max)
                _movers[i] = new Vector4(position, mover.Radius);
        }
    }
}
