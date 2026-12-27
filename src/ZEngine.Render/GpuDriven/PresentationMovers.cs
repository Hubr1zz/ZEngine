using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// Presentation movers of the frame (S5): spheres (xyz centre, w radius) that push grass aside and displace water. The
/// scene's scripted movers (<see cref="Scene.Movers"/>, positioned at the render clock, their ball meshes moved along) and,
/// once a host calls <see cref="Set"/>, the host's: instead of the scripted ones or together with them. The first one is the
/// player the grass window follows. Presentation only (D10): nothing here feeds the simulation.
/// </summary>
public sealed class PresentationMovers
{
    public const int Max = 4;

    private readonly Vector4[] _movers = new Vector4[Max];
    private readonly Vector4[] _host = new Vector4[Max];
    private int _hostCount = -1;
    private bool _keepsScripted;

    /// <summary>Active movers this frame.</summary>
    public int Count { get; private set; }

    public Vector4 this[int index] => _movers[index];

    /// <summary>
    /// Host movers (at most <see cref="Max"/>) from the next frame; empty = none. They replace the scripted ones, whose balls
    /// then stand still, unless <paramref name="keepScripted"/>: then the host's first one (the player) stays first, the
    /// scripted ones follow and the rest of the host's fill what is left of <see cref="Max"/>.
    /// </summary>
    public void Set(ReadOnlySpan<Vector4> movers, bool keepScripted = false)
    {
        _hostCount = Math.Min(movers.Length, Max);
        _keepsScripted = keepScripted;
        movers[.._hostCount].CopyTo(_host);
    }

    /// <summary>Forgets the host's movers: the scripted ones alone again.</summary>
    public void Clear() => _hostCount = -1;

    /// <summary>Positions the scripted movers at <paramref name="seconds"/> and moves their meshes; allocation-free.</summary>
    public void Update(SceneResources scene, float seconds)
    {
        var scripted = scene.Scene.Movers;
        Span<Vector4> spheres = stackalloc Vector4[Max];
        var count = 0;
        for (var i = 0; (_hostCount < 0 || _keepsScripted) && i < scripted.Count; i++)
        {
            var mover = scripted[i];
            var position = mover.PositionAt(seconds, scene.Scene.Field);
            scene.SetInstanceTransform(mover.Instance, Matrix4x4.CreateScale(mover.Radius) * Matrix4x4.CreateTranslation(position));
            if (count < Max)
                spheres[count++] = new Vector4(position, mover.Radius);
        }
        Merge(spheres[..count]);
    }

    /// <summary>The movers of the frame from the host's and the <paramref name="scripted"/> ones that take part.</summary>
    internal void Merge(ReadOnlySpan<Vector4> scripted)
    {
        Count = 0;
        if (_hostCount > 0)
            _movers[Count++] = _host[0];
        for (var i = 0; i < scripted.Length && Count < Max; i++)
            _movers[Count++] = scripted[i];
        for (var i = 1; i < _hostCount && Count < Max; i++)
            _movers[Count++] = _host[i];
    }
}
