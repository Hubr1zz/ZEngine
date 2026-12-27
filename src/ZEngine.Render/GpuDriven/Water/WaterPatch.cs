using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// The interactive shallow-water patch of a field scene (S5, docs/S5GPU驱动.md 7): a square of
/// <see cref="Resolution"/>² cells centred on <see cref="Center"/>, the bed sampled from the field ground at the cell
/// centres, filled up to <see cref="Level"/> at load. Cell (i, j) centre = <see cref="Origin"/> + (i + 0.5, j + 0.5) x
/// <see cref="CellSize"/>.
/// </summary>
public sealed class WaterPatch
{
    public WaterPatch(Vector2 center, float size, int resolution, float level, FieldGrid ground)
    {
        Center = center;
        Size = size;
        Resolution = resolution;
        Level = level;
        Bed = new float[resolution * resolution];
        Depth = new float[resolution * resolution];
        for (var j = 0; j < resolution; j++)
        {
            for (var i = 0; i < resolution; i++)
            {
                var cell = CellCenter(i, j);
                var k = j * resolution + i;
                Bed[k] = ground.Sample(cell.X, cell.Y);
                Depth[k] = MathF.Max(level - Bed[k], 0f);
            }
        }
    }

    public Vector2 Center { get; }

    public float Size { get; }

    public int Resolution { get; }

    /// <summary>Initial water surface height (m).</summary>
    public float Level { get; }

    public float CellSize => Size / Resolution;

    public Vector2 Origin => Center - new Vector2(Size * 0.5f);

    /// <summary>Bed height per cell, row-major (row j = z).</summary>
    public float[] Bed { get; }

    /// <summary>Initial water depth per cell (level - bed, at least 0).</summary>
    public float[] Depth { get; }

    /// <summary>Whether the water at rest covers world (x, z) (nearest cell).</summary>
    public bool Covers(float x, float z)
    {
        var q = (new Vector2(x, z) - Origin) / CellSize;
        if (q.X < 0f || q.Y < 0f || q.X >= Resolution || q.Y >= Resolution)
            return false;
        return Depth[(int)q.Y * Resolution + (int)q.X] > 0f;
    }

    public Vector2 CellCenter(int i, int j) => Origin + new Vector2(i + 0.5f, j + 0.5f) * CellSize;
}
