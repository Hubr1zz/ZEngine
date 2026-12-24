using System.Globalization;
using System.Numerics;

namespace ZEngine.Core;

/// <summary>
/// A cube of the streaming grid, counted from the world origin. Ordered by x, then y, then z; everything that visits
/// several cells does it in this order. Text form <c>x_y_z</c>, e.g. <c>-1_0_3</c>.
/// </summary>
public readonly record struct CellId(int X, int Y, int Z) : IComparable<CellId>
{
    /// <summary>The cell of size <paramref name="cell"/> that holds <paramref name="point"/> (lower bounds belong to the cell).</summary>
    public static CellId Of(Vector3 point, float cell) => new((int)MathF.Floor(point.X / cell), (int)MathF.Floor(point.Y / cell), (int)MathF.Floor(point.Z / cell));

    public Vector3 Min(float cell) => new Vector3(X, Y, Z) * cell;

    public Vector3 Max(float cell) => new Vector3(X + 1, Y + 1, Z + 1) * cell;

    /// <summary>Distance from <paramref name="point"/> to the cell's box, 0 inside.</summary>
    public float Distance(Vector3 point, float cell) => BoxDistance(point, Min(cell), Max(cell));

    /// <summary>Distance from a point to an axis-aligned box, 0 inside.</summary>
    public static float BoxDistance(Vector3 point, Vector3 min, Vector3 max) => Vector3.Distance(point, Vector3.Clamp(point, min, max));

    /// <summary>Every cell that touches the box, in order.</summary>
    public static IEnumerable<CellId> Overlapping(Vector3 min, Vector3 max, float cell)
    {
        var first = Of(min, cell);
        var last = Of(max, cell);
        for (var x = first.X; x <= last.X; x++)
        {
            for (var y = first.Y; y <= last.Y; y++)
            {
                for (var z = first.Z; z <= last.Z; z++)
                    yield return new CellId(x, y, z);
            }
        }
    }

    public int CompareTo(CellId other)
    {
        if (X != other.X)
            return X.CompareTo(other.X);
        if (Y != other.Y)
            return Y.CompareTo(other.Y);
        return Z.CompareTo(other.Z);
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{X}_{Y}_{Z}");

    public static bool TryParse(string text, out CellId id)
    {
        id = default;
        var parts = text.Split('_');
        if (parts.Length != 3 || !TryPart(parts[0], out var x) || !TryPart(parts[1], out var y) || !TryPart(parts[2], out var z))
            return false;
        id = new CellId(x, y, z);
        return true;
    }

    private static bool TryPart(string text, out int value) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
}
