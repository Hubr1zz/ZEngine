using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Streaming;

/// <summary>
/// Draws the procedural ground (<see cref="TerrainComponent"/>) and its blocks: a mesh derived from the scene text, the
/// very triangles the creatures stand on. A scene loaded whole gets it added; the regions of a world get it in their cells.
/// </summary>
public static class TerrainView
{
    private static readonly Vector4 TerrainColor = new(0.42f, 0.4f, 0.36f, 1f);
    private static readonly Vector4 BlockColor = new(0.5f, 0.47f, 0.42f, 1f);

    // The last one built: the editor asks after every edit, mostly for the same ground. Regions are derived on several threads.
    private static readonly Lock _lock = new();
    private static string _text = "";
    private static Mesh? _ground;
    private static Mesh? _blocks;

    /// <summary>Adds the ground of the scene's terrain components, if it has any.</summary>
    public static void Add(Scene scene, ComposedScene source)
    {
        if (!source.Each<TerrainComponent>().Any())
            return;
        var (ground, blocks) = Build(source);
        var material = scene.DefaultMaterialIndex();
        Place(ground, TerrainColor);
        if (blocks != null)
            Place(blocks, BlockColor);

        void Place(Mesh mesh, Vector4 color)
        {
            var index = scene.Meshes.IndexOf(mesh);
            if (index < 0)
            {
                index = scene.Meshes.Count;
                scene.Meshes.Add(mesh);
            }
            scene.Instances.Add(new MeshInstance(index, Matrix4x4.Identity, color, material));
        }
    }

    private static (Mesh Ground, Mesh? Blocks) Build(ComposedScene source)
    {
        var text = source.ContentText("terrain", "terrain_block");
        lock (_lock)
        {
            if (_ground != null && text == _text)
                return (_ground, _blocks);
            var terrain = new Terrain(TerrainDesc.FromScene(source));
            var (vertices, indices) = terrain.BuildMesh();
            var heightfieldTriangles = terrain.Resolution * terrain.Resolution * 2;
            _ground = FlatMesh("creature.terrain", vertices, indices, 0, heightfieldTriangles);
            _blocks = indices.Length / 3 == heightfieldTriangles ? null : FlatMesh("creature.blocks", vertices, indices, heightfieldTriangles, indices.Length / 3);
            _text = text;
            return (_ground, _blocks);
        }
    }

    // Unwelded triangles with face normals (flat shading) for triangles [first, end) of the terrain mesh.
    private static Mesh FlatMesh(string name, Vector3[] vertices, int[] indices, int first, int end)
    {
        var count = (end - first) * 3;
        var positions = new List<Vector3>(count);
        var normals = new List<Vector3>(count);
        var uvs = new List<Vector2>(count);
        var order = new uint[count];
        for (var triangle = first; triangle < end; triangle++)
        {
            var a = vertices[indices[triangle * 3]];
            var b = vertices[indices[triangle * 3 + 1]];
            var c = vertices[indices[triangle * 3 + 2]];
            var normal = Vector3.Normalize(Vector3.Cross(b - a, c - a));
            foreach (var vertex in (ReadOnlySpan<Vector3>)[a, b, c])
            {
                order[positions.Count] = (uint)positions.Count;
                positions.Add(vertex);
                normals.Add(normal);
                uvs.Add(new Vector2(vertex.X + vertex.Y, vertex.Z + vertex.Y));
            }
        }
        return Mesh.Create(name, positions, normals, uvs, null, null, order);
    }
}
