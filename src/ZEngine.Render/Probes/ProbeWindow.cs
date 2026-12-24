namespace ZEngine.Render;

/// <summary>
/// Placement of the probes of a streamed world (D22 "流式世界的探针"): 128x64x128 probes around the camera. Probe (x, y, z)
/// stands at (x, y, z) x <paramref name="spacing"/> from the world origin. Beyond the loaded box, and fading towards its
/// edge, the picture has light.ambient only.
/// </summary>
/// <param name="hasTwoStates">The louver makes a difference (<see cref="ProbeVolume.HasTwoStates"/>).</param>
public sealed class ProbeWindow(float spacing, bool hasTwoStates) : BoxWindow(spacing, TileCells)
{
    /// <summary>Probes along a tile.</summary>
    public const int TileCells = 16;

    public const int ProbesPerTile = TileCells * TileCells * TileCells;

    public float Spacing { get; } = spacing;

    public bool HasTwoStates { get; } = hasTwoStates;

    /// <summary>Sets of coefficients behind each other in the texture: louver open, sky, and louver closed if it matters.</summary>
    public int Layers => HasTwoStates ? 3 : 2;

    /// <summary>Bytes of the aux values and the walls of a tile, one after the other.</summary>
    public const int AuxBytesPerTile = ProbesPerTile * (ProbeVolume.AuxBytes + ProbeVolume.WallBytes);

    /// <summary>Bytes of the coefficients of a tile: half floats, one layer after the other.</summary>
    public int ShBytesPerTile => Layers * ProbesPerTile * ProbeVolume.Coefficients * 2;
}
