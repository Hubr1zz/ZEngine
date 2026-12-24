using System.Numerics;

namespace ZEngine.Render;

/// <summary>One evaluated template vertex: world position before wind, atlas uv, wind sway weight (0 at the anchor).</summary>
public readonly record struct TemplateVertex(Vector3 World, Vector2 Uv, float Sway);

/// <summary>
/// Index templates of the GPU-driven instance kinds and the CPU mirror of <c>card_vertex</c> / <c>batch_vertex</c> in
/// gpu_instances.wgsl. A template is a quad strip: strip vertex v is level v / 2 (0..segments) on side v % 2 (0 = -right,
/// 1 = +right); there is no vertex buffer, the vertex shader rebuilds the position from the instance. Draws are batched:
/// one GPU instance covers <see cref="BatchSize"/> visible cards, its index template repeating the strip for each, so the
/// vertex warps stay full (plain instancing of 4-18 vertex strips leaves them mostly idle) and indexed vertex reuse is
/// kept (non-indexed pulling would run 48 instead of 18 vertices per hanging strip). Slots past the visible count hold
/// <see cref="InstanceLayout.NoInstance"/> and collapse to a point. Card and hang strips reproduce the meshes of
/// <see cref="FoliageMeshBuilder"/> exactly (same formulas, before packing).
/// </summary>
public static class InstanceTemplates
{
    public const int KindCount = 4;

    /// <summary>Strip segments per kind (<see cref="InstanceKind"/> order).</summary>
    public static int Segments(InstanceKind kind) => kind switch
    {
        InstanceKind.Flat => 1,
        InstanceKind.Card => 3,
        InstanceKind.Hang => 8,
        _ => 4,
    };

    /// <summary>Visible cards per GPU instance of a draw.</summary>
    public const int BatchSize = 64;

    /// <summary>Vertices of one strip: (segments + 1) x 2.</summary>
    public static int StripVertices(int segments) => (segments + 1) * 2;

    /// <summary>Indices of one strip: per segment the triangles (a, a+1, a+3) and (a, a+3, a+2), a = 2 x segment.</summary>
    public static int IndicesPerCard(InstanceKind kind) => Segments(kind) * 6;

    /// <summary>All kinds' batch index templates (<see cref="BatchSize"/> strips each) back to back, and each kind's first index.</summary>
    public static (uint[] Indices, int[] FirstIndex) BuildIndices()
    {
        var first = new int[KindCount];
        var indices = new List<uint>();
        for (var k = 0; k < KindCount; k++)
        {
            first[k] = indices.Count;
            var segments = Segments((InstanceKind)k);
            for (var card = 0; card < BatchSize; card++)
            {
                for (var segment = 0; segment < segments; segment++)
                {
                    var a = (uint)(card * StripVertices(segments) + segment * 2);
                    indices.AddRange([a, a + 1, a + 3, a, a + 3, a + 2]);
                }
            }
        }
        return ([.. indices], first);
    }

    /// <summary>Slot in the draw's visible region and strip vertex of vertex <paramref name="vertex"/> of GPU instance <paramref name="batch"/> (CPU mirror of batch_vertex).</summary>
    public static (int Slot, int StripVertex) BatchVertex(int batch, int vertex, int segments)
    {
        var strip = StripVertices(segments);
        return (batch * BatchSize + vertex / strip, vertex % strip);
    }

    /// <summary>Template vertex <paramref name="vertex"/> of a card, hang or flat instance (CPU mirror of card_vertex).</summary>
    public static TemplateVertex CardVertex(in GpuDrawInstance instance, int vertex)
    {
        var kind = instance.Kind;
        var segments = Segments(kind);
        var level = vertex / 2;
        var side = vertex % 2;
        var s = level / (float)segments;
        var axis = DrawInstancePacking.OctDecode(instance.Axis);
        var facing = DrawInstancePacking.OctDecode(instance.Facing);
        var right = Vector3.Normalize(Vector3.Cross(axis, facing));
        var hw = instance.Width * 0.5f;
        var uv0 = DrawInstancePacking.UnpackUnorm2x16(instance.Uv0);
        var uv1 = DrawInstancePacking.UnpackUnorm2x16(instance.Uv1);
        var u = side == 1 ? uv0.X + uv1.X : uv0.X;
        Vector3 center;
        float v;
        var sway = 0f;
        if (kind == InstanceKind.Flat)
        {
            center = instance.Position + facing * 0.01f + axis * (instance.Height * 0.5f) - axis * (instance.Height * s);
            v = uv0.Y + uv1.Y * s;
        }
        else
        {
            var hanging = kind == InstanceKind.Hang;
            center = instance.Position + axis * (instance.Height * s) + facing * (instance.Bend * instance.Height * s * s);
            v = hanging ? uv0.Y + uv1.Y * s : uv0.Y + uv1.Y * (1f - s);
            if (s > 0f)
                sway = MathF.Pow(s, hanging ? 1.5f : 2f);
        }
        return new TemplateVertex(center + right * (side == 1 ? hw : -hw), new Vector2(u, v), sway);
    }

    /// <summary>
    /// Conservative bounding sphere (centre, radius) of an instance before wind and interaction; the cull adds the
    /// runtime sway margin. Mirrors instance_sphere in gpu_instances.wgsl.
    /// </summary>
    public static Vector4 Sphere(in GpuDrawInstance instance)
    {
        var h = instance.Height;
        var w = instance.Width;
        var kind = instance.Kind;
        if (kind == InstanceKind.Flat)
            return new Vector4(instance.Position, 0.5f * MathF.Sqrt(w * w + h * h) + 0.02f);
        var axis = DrawInstancePacking.OctDecode(instance.Axis);
        var center = instance.Position + axis * (h * 0.5f);
        if (kind == InstanceKind.Blade)
            return new Vector4(center, h * 1.2f + w * 0.5f);
        return new Vector4(center, h * (0.5f + MathF.Abs(instance.Bend)) + w * 0.5f + 0.02f);
    }
}

/// <summary>Turns parsed <c>.dressing</c> foliage records into GPU-driven instances (one per card; a cross gives three).</summary>
public static class FoliageInstances
{
    public static void AddCard(List<GpuDrawInstance> target, in FoliageCard card, int material)
    {
        var (axis, facing) = FoliageMeshBuilder.Frame(card.Axis, card.Normal);
        var shade = Vector3.Normalize(facing * 0.35f + axis * 0.65f);
        target.Add(Pack(card, material, InstanceKind.Card, axis, facing, shade, card.Bend));
    }

    public static void AddCross(List<GpuDrawInstance> target, in FoliageCard card, int material)
    {
        var (axis, facing) = FoliageMeshBuilder.Frame(card.Axis, card.Normal);
        for (var k = 0; k < 3; k++)
        {
            var rotation = Quaternion.CreateFromAxisAngle(axis, k * MathF.PI / 3f);
            var n = Vector3.Transform(facing, rotation);
            var shade = Vector3.Normalize(n * 0.3f + axis * 0.7f);
            target.Add(Pack(card, material, InstanceKind.Card, axis, n, shade, card.Bend * (k == 1 ? -1f : 1f)));
        }
    }

    public static void AddHang(List<GpuDrawInstance> target, in FoliageCard card, int material)
    {
        var (axis, facing) = FoliageMeshBuilder.Frame(card.Axis, card.Normal);
        var shade = Vector3.Normalize(facing * 0.7f + Vector3.UnitY * 0.3f);
        target.Add(Pack(card, material, InstanceKind.Hang, axis, facing, shade, card.Bend));
    }

    public static void AddFlat(List<GpuDrawInstance> target, in FoliageCard card, int material)
    {
        var n = Vector3.Normalize(card.Normal);
        var up = card.Axis - n * Vector3.Dot(card.Axis, n);
        if (up.LengthSquared() < 1e-8f)
            up = FoliageMeshBuilder.Perpendicular(n);
        up = Vector3.Normalize(up);
        target.Add(Pack(card, material, InstanceKind.Flat, up, n, n, 0f));
    }

    private static GpuDrawInstance Pack(in FoliageCard card, int material, InstanceKind kind, Vector3 axis, Vector3 facing, Vector3 shade, float bend)
    {
        return new GpuDrawInstance
        {
            Position = card.Position,
            Width = card.Width,
            Axis = DrawInstancePacking.OctEncode(axis),
            Facing = DrawInstancePacking.OctEncode(facing),
            Shade = DrawInstancePacking.OctEncode(shade),
            Height = card.Height,
            Uv0 = DrawInstancePacking.PackUnorm2x16(card.Uv.X, card.Uv.Y),
            Uv1 = DrawInstancePacking.PackUnorm2x16(card.Uv.Z, card.Uv.W),
            Bend = bend,
            Look = DrawInstancePacking.PackUnorm2x16(card.Luminance * 0.5f, FoliageMeshBuilder.Phase(card.Position)),
            MaterialKind = GpuDrawInstance.PackMaterialKind(material, kind),
        };
    }
}
