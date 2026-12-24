using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// Interleaved vertices plus u32 triangle indices. Vertex layout (16 floats): position xyz, normal xyz, uv0 xy,
/// tangent xyzw (w = bitangent handedness), color rgb (glTF COLOR_0, white when absent), cavity (glTF _CAVITY:
/// geometry-scale crevice amount 0 = open .. 1 = deep corner, 0 when absent; read only by the layer 2 grime mask).
/// </summary>
public sealed class Mesh
{
    public const int FloatsPerVertex = 16;
    public const int Stride = FloatsPerVertex * sizeof(float);
    public const int NormalOffset = 3 * sizeof(float);
    public const int UvOffset = 6 * sizeof(float);
    public const int TangentOffset = 8 * sizeof(float);
    public const int ColorOffset = 12 * sizeof(float);
    public const int CavityOffset = 15 * sizeof(float);

    /// <summary>Most levels of detail of one mesh, itself included.</summary>
    public const int MaxLevels = 4;

    public Mesh(string name, float[] vertices, uint[] indices)
    {
        if (vertices.Length % FloatsPerVertex != 0)
            throw new ArgumentException("vertex data is not a whole number of vertices", nameof(vertices));
        Name = name;
        Vertices = vertices;
        Indices = indices;
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (var i = 0; i < vertices.Length; i += FloatsPerVertex)
        {
            var position = new Vector3(vertices[i], vertices[i + 1], vertices[i + 2]);
            min = Vector3.Min(min, position);
            max = Vector3.Max(max, position);
        }
        BoundsMin = min;
        BoundsMax = max;
        CullMin = min;
        CullMax = max;
    }

    public string Name { get; }

    public float[] Vertices { get; }

    public uint[] Indices { get; }

    public int VertexCount => Vertices.Length / FloatsPerVertex;

    public Vector3 BoundsMin { get; }

    public Vector3 BoundsMax { get; }

    /// <summary>
    /// The same thing with fewer triangles, finest first (levels 1, 2, ..; empty = only this one). Only drawing knows them:
    /// the draws pick a level by its size on screen (<see cref="MeshDrawResources"/>), everything else uses this mesh. A
    /// level without triangles draws nothing.
    /// </summary>
    public IReadOnlyList<Mesh> Lods { get; private set; } = [];

    /// <summary>Box the draws cull with and measure the size on screen by: around all levels, and around all parts of a model with several materials.</summary>
    public Vector3 CullMin { get; private set; }

    public Vector3 CullMax { get; private set; }

    /// <summary>This mesh and its <see cref="Lods"/>.</summary>
    public IEnumerable<Mesh> Levels() => Lods.Prepend(this);

    /// <param name="lods">At most <see cref="MaxLevels"/> - 1.</param>
    /// <param name="cullMin">See <see cref="CullMin"/>.</param>
    /// <param name="cullMax">See <see cref="CullMin"/>.</param>
    public void SetLods(IReadOnlyList<Mesh> lods, Vector3 cullMin, Vector3 cullMax)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lods.Count, MaxLevels - 1);
        Lods = lods;
        CullMin = cullMin;
        CullMax = cullMax;
    }

    /// <summary>
    /// Interleaves attribute streams. Missing tangents are generated from uv derivatives (per-triangle accumulation,
    /// Gram-Schmidt, w = handedness); without uvs the tangent is (1,0,0,1).
    /// </summary>
    public static Mesh Create(string name, IList<Vector3> positions, IList<Vector3> normals, IList<Vector2>? uvs, IList<Vector4>? tangents, IList<Vector4>? colors, uint[] indices, IList<float>? cavity = null)
    {
        tangents ??= GenerateTangents(positions, normals, uvs, indices);
        var vertices = new float[positions.Count * FloatsPerVertex];
        for (var i = 0; i < positions.Count; i++)
        {
            var o = i * FloatsPerVertex;
            var uv = Vector2.Zero;
            if (uvs != null)
                uv = uvs[i];
            var color = Vector4.One;
            if (colors != null)
                color = colors[i];
            Write(vertices, o, positions[i]);
            Write(vertices, o + 3, normals[i]);
            vertices[o + 6] = uv.X;
            vertices[o + 7] = uv.Y;
            var tangent = tangents[i];
            vertices[o + 8] = tangent.X;
            vertices[o + 9] = tangent.Y;
            vertices[o + 10] = tangent.Z;
            vertices[o + 11] = tangent.W;
            Write(vertices, o + 12, new Vector3(color.X, color.Y, color.Z));
            if (cavity != null)
                vertices[o + 15] = Math.Clamp(cavity[i], 0f, 1f);
        }
        return new Mesh(name, vertices, indices);
    }

    public static Vector4[] GenerateTangents(IList<Vector3> positions, IList<Vector3> normals, IList<Vector2>? uvs, uint[] indices)
    {
        var result = new Vector4[positions.Count];
        if (uvs == null)
        {
            Array.Fill(result, new Vector4(1f, 0f, 0f, 1f));
            return result;
        }
        var tangentSum = new Vector3[positions.Count];
        var bitangentSum = new Vector3[positions.Count];
        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            var i0 = (int)indices[t];
            var i1 = (int)indices[t + 1];
            var i2 = (int)indices[t + 2];
            var edge1 = positions[i1] - positions[i0];
            var edge2 = positions[i2] - positions[i0];
            var duv1 = uvs[i1] - uvs[i0];
            var duv2 = uvs[i2] - uvs[i0];
            var determinant = duv1.X * duv2.Y - duv2.X * duv1.Y;
            if (MathF.Abs(determinant) < 1e-12f)
                continue;
            var r = 1f / determinant;
            var tangent = (edge1 * duv2.Y - edge2 * duv1.Y) * r;
            var bitangent = (edge2 * duv1.X - edge1 * duv2.X) * r; // dP/dv
            foreach (var index in (ReadOnlySpan<int>)[i0, i1, i2])
            {
                tangentSum[index] += tangent;
                bitangentSum[index] += bitangent;
            }
        }
        for (var i = 0; i < result.Length; i++)
        {
            var n = normals[i];
            var tangent = tangentSum[i] - n * Vector3.Dot(n, tangentSum[i]);
            if (tangent.LengthSquared() < 1e-20f)
                tangent = AnyPerpendicular(n);
            tangent = Vector3.Normalize(tangent);
            // glTF normal maps are +Y up in the image while uv v grows downward, so the bitangent is -dP/dv
            // (MikkTSpace on flipped v): w = -1 when cross(n, t) points along +dP/dv.
            var handedness = 1f;
            if (Vector3.Dot(Vector3.Cross(n, tangent), bitangentSum[i]) > 0f)
                handedness = -1f;
            result[i] = new Vector4(tangent, handedness);
        }
        return result;
    }

    private static Vector3 AnyPerpendicular(Vector3 n)
    {
        var axis = Vector3.UnitX;
        if (MathF.Abs(n.X) > 0.9f)
            axis = Vector3.UnitY;
        return Vector3.Cross(axis, n);
    }

    private static void Write(float[] vertices, int offset, Vector3 value)
    {
        vertices[offset] = value.X;
        vertices[offset + 1] = value.Y;
        vertices[offset + 2] = value.Z;
    }
}

/// <summary>A placed mesh: world matrix, base color factor and material index.</summary>
public readonly record struct MeshInstance(int MeshIndex, Matrix4x4 World, Vector4 BaseColor, int MaterialIndex);
