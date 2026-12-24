using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// One parsed foliage record of a <c>.dressing</c> file: anchor <see cref="Position"/>, growth axis, facing normal,
/// size, bend, luminance multiplier and the tile's uv rect (u0, v0, du, dv).
/// </summary>
public readonly record struct FoliageCard(Vector3 Position, Vector3 Axis, Vector3 Normal, float Width, float Height, float Bend, float Luminance, Vector4 Uv);

/// <summary>
/// Accumulates the cards of one dressing material into a single static mesh in world space (one draw per material).
/// Vertex color carries the foliage data the geometry shader reads instead of a tint: r = wind sway weight (0 at the
/// anchor), g = wind phase 0..1, b = luminance multiplier x 0.5. Normals are bent toward the light-catching side
/// (standing plants up, hanging strands outward) so thin cards shade like volumes instead of flickering planes.
/// </summary>
public sealed class FoliageMeshBuilder(int materialIndex)
{
    private const int HangSegments = 8;
    private const int CardSegments = 3;

    private readonly List<Vector3> _positions = [];
    private readonly List<Vector3> _normals = [];
    private readonly List<Vector2> _uvs = [];
    private readonly List<Vector4> _tangents = [];
    private readonly List<Vector4> _colors = [];
    private readonly List<uint> _indices = [];

    public int MaterialIndex { get; } = materialIndex;

    public bool IsEmpty => _indices.Count == 0;

    public Mesh Build(string name) => Mesh.Create(name, _positions, _normals, _uvs, _tangents, _colors, [.. _indices]);

    /// <summary>Upright card: image bottom at the anchor, top at anchor + axis x height, leaning along the normal.</summary>
    public void AddCard(FoliageCard card)
    {
        var (axis, facing) = Frame(card.Axis, card.Normal);
        var shade = Vector3.Normalize(facing * 0.35f + axis * 0.65f);
        Strip(card, axis, facing, shade, CardSegments, false, 2f);
    }

    /// <summary>Three cards at 60° around the growth axis, starting at the facing direction.</summary>
    public void AddCross(FoliageCard card)
    {
        var (axis, facing) = Frame(card.Axis, card.Normal);
        for (var k = 0; k < 3; k++)
        {
            var rotation = Quaternion.CreateFromAxisAngle(axis, k * MathF.PI / 3f);
            var n = Vector3.Transform(facing, rotation);
            var shade = Vector3.Normalize(n * 0.3f + axis * 0.7f);
            Strip(card with { Bend = card.Bend * (k == 1 ? -1f : 1f) }, axis, n, shade, CardSegments, false, 2f);
        }
    }

    /// <summary>Hanging strip: image top at the anchor, segments down the axis, arcing out along the normal.</summary>
    public void AddHang(FoliageCard card)
    {
        var (axis, facing) = Frame(card.Axis, card.Normal);
        var shade = Vector3.Normalize(facing * 0.7f + Vector3.UnitY * 0.3f);
        Strip(card, axis, facing, shade, HangSegments, true, 1.5f);
    }

    /// <summary>Quad on a surface (normal = surface normal, axis = image up), lifted 1 cm, no wind.</summary>
    public void AddFlat(FoliageCard card)
    {
        var n = Vector3.Normalize(card.Normal);
        var up = card.Axis - n * Vector3.Dot(card.Axis, n);
        if (up.LengthSquared() < 1e-8f)
            up = Perpendicular(n);
        up = Vector3.Normalize(up);
        var right = Vector3.Cross(up, n);
        var center = card.Position + n * 0.01f;
        var hw = card.Width * 0.5f;
        var hh = card.Height * 0.5f;
        var color = new Vector4(0f, Phase(card.Position), card.Luminance * 0.5f, 1f);
        var start = (uint)_positions.Count;
        var uv = card.Uv;
        Vertex(center - right * hw + up * hh, n, new Vector2(uv.X, uv.Y), right, color);
        Vertex(center + right * hw + up * hh, n, new Vector2(uv.X + uv.Z, uv.Y), right, color);
        Vertex(center + right * hw - up * hh, n, new Vector2(uv.X + uv.Z, uv.Y + uv.W), right, color);
        Vertex(center - right * hw - up * hh, n, new Vector2(uv.X, uv.Y + uv.W), right, color);
        Quad(start, start + 1, start + 2, start + 3);
    }

    /// <summary>
    /// Segmented quad strip along <paramref name="axis"/>. Hanging strips map image top (v0) to the anchor; upright cards
    /// map image bottom (v1) to the anchor. Sway weight = s^<paramref name="swayPower"/> with s = 0 at the anchor.
    /// </summary>
    private void Strip(FoliageCard card, Vector3 axis, Vector3 facing, Vector3 shade, int segments, bool hanging, float swayPower)
    {
        var right = Vector3.Normalize(Vector3.Cross(axis, facing));
        var hw = card.Width * 0.5f;
        var phase = Phase(card.Position);
        var start = (uint)_positions.Count;
        for (var i = 0; i <= segments; i++)
        {
            var s = i / (float)segments;
            var center = card.Position + axis * (card.Height * s) + facing * (card.Bend * card.Height * s * s);
            var v = hanging ? card.Uv.Y + card.Uv.W * s : card.Uv.Y + card.Uv.W * (1f - s);
            var color = new Vector4(MathF.Pow(s, swayPower), phase, card.Luminance * 0.5f, 1f);
            Vertex(center - right * hw, shade, new Vector2(card.Uv.X, v), right, color);
            Vertex(center + right * hw, shade, new Vector2(card.Uv.X + card.Uv.Z, v), right, color);
        }
        for (var i = 0; i < segments; i++)
        {
            var a = start + (uint)(i * 2);
            Quad(a, a + 1, a + 3, a + 2);
        }
    }

    private void Vertex(Vector3 position, Vector3 normal, Vector2 uv, Vector3 tangent, Vector4 color)
    {
        _positions.Add(position);
        _normals.Add(normal);
        _uvs.Add(uv);
        _tangents.Add(new Vector4(tangent, 1f));
        _colors.Add(color);
    }

    private void Quad(uint a, uint b, uint c, uint d)
    {
        _indices.Add(a);
        _indices.Add(b);
        _indices.Add(c);
        _indices.Add(a);
        _indices.Add(c);
        _indices.Add(d);
    }

    /// <summary>Normalized growth axis and the facing normal made perpendicular to it.</summary>
    internal static (Vector3 Axis, Vector3 Facing) Frame(Vector3 axis, Vector3 normal)
    {
        axis = Vector3.Normalize(axis);
        var facing = normal - axis * Vector3.Dot(normal, axis);
        if (facing.LengthSquared() < 1e-8f)
            facing = Perpendicular(axis);
        return (axis, Vector3.Normalize(facing));
    }

    internal static Vector3 Perpendicular(Vector3 n)
    {
        var other = MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        return Vector3.Normalize(Vector3.Cross(other, n));
    }

    /// <summary>Stable 0..1 phase from the anchor position (neighbouring plants sway out of step).</summary>
    internal static float Phase(Vector3 p)
    {
        var h = MathF.Sin(Vector3.Dot(p, new Vector3(12.9898f, 78.233f, 37.719f))) * 43758.547f;
        return h - MathF.Floor(h);
    }
}
