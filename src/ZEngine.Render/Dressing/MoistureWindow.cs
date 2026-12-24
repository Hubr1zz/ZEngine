namespace ZEngine.Render;

/// <summary>
/// Placement of the moisture field of a streamed world (docs/雨淋潮湿.md 12.3). Beyond the loaded box the shader uses the
/// world's base value and height ramp without sources and regions.
/// </summary>
public sealed class MoistureWindow(MoistureSettings settings) : BoxWindow(settings.Cell, TileCells)
{
    /// <summary>Cells along a tile.</summary>
    public const int TileCells = 32;

    public const int BytesPerTile = TileCells * TileCells * TileCells;

    public MoistureSettings Settings { get; } = settings;
}
