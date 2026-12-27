using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// A material of a <c>.dressing</c> file before a palette names its rows. <paramref name="AverageColor"/> is linear,
/// <paramref name="Row2"/> may be <see cref="MaterialEntry.NoRow"/>.
/// </summary>
public sealed record DressingMaterial(string Name, string Row, string Row2, float Row2Weight, Vector3 AverageColor, float AlphaCutoff, float Wrap, float Wind)
{
    /// <summary>Light through the cards (transmission.wgsl), 0 = none; the parts painted with <see cref="Row2"/> count as thick.</summary>
    public float Transmission { get; init; }

    /// <summary>Palette row that colors it, or <see cref="MaterialEntry.NoRow"/>.</summary>
    public string TransmissionRow { get; init; } = MaterialEntry.NoRow;

    /// <summary>Thickest body it gets through (m).</summary>
    public float TransmissionDepth { get; init; } = MaterialEntry.DefaultTransmissionDepth;

    /// <summary>The scene material; throws <see cref="FormatException"/> when <paramref name="palette"/> has no such row.</summary>
    /// <param name="atlas">Scene texture index of the foliage atlas.</param>
    public Material Resolve(Palette palette, int atlas)
    {
        var hasRow2 = Row2 != MaterialEntry.NoRow;
        return new Material($"dressing.{Name}", FindRow(palette, Row, "row"), 0f, AverageColor, false)
        {
            SecondaryRow = hasRow2 ? FindRow(palette, Row2, "row2") : 0,
            SecondaryWeight = hasRow2 ? Row2Weight : 0f,
            BaseColorTexture = atlas,
            Foliage = true,
            AlphaCutoff = AlphaCutoff,
            Wrap = Wrap,
            Wind = Wind,
            Transmission = Transmission,
            TransmissionRow = TransmissionRow != MaterialEntry.NoRow ? FindRow(palette, TransmissionRow, "transmission_row") : GpuMaterial.NoRow,
            TransmissionDepth = TransmissionDepth,
            DoubleSided = true,
        };
    }

    private uint FindRow(Palette palette, string row, string key)
    {
        var found = palette.FindRow(row) ?? throw new FormatException($"'material.{Name}.{key}': palette '{palette.Name}' has no row '{row}'");
        return (uint)found.Index;
    }
}

/// <summary>What a <c>.dressing</c> file says (<see cref="DressingFile.Read"/>), independent of the palette and of the pixels of its atlases.</summary>
public sealed class DressingData
{
    /// <summary>Full path.</summary>
    public required string FoliageAtlas { get; init; }

    /// <summary>Full path.</summary>
    public required string DecalAtlas { get; init; }

    public required IReadOnlyList<DressingMaterial> Materials { get; init; }

    /// <summary>In file order, one entry after the other; their material index counts into <see cref="Materials"/>.</summary>
    public List<GpuDrawInstance> Cards { get; } = [];

    /// <summary>Of the gated entries, ascending.</summary>
    public List<FoliageGate> Gates { get; } = [];

    public List<Decal> Decals { get; } = [];

    /// <summary>Foliage entries (a cross is one entry of three cards).</summary>
    public int Foliage { get; internal set; }

    /// <summary>Vertices of the cards.</summary>
    public int Vertices { get; internal set; }

    /// <summary>World bounds of the cards before wind; null = no cards.</summary>
    public (Vector3 Min, Vector3 Max)? Bounds { get; internal set; }
}
