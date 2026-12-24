using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// Imported models and box meshes kept between loads of the same scene (the editor rebuilds its scene after every change):
/// the same file gives the same <see cref="Mesh"/> and <see cref="TextureImage"/> objects until it changes on disk. Not
/// safe for use from two threads.
/// </summary>
public sealed class SceneCache
{
    private readonly Dictionary<string, (DateTime Write, long Length, Scene? Model, string Error)> _models = new(StringComparer.Ordinal);
    private readonly Dictionary<Vector3, Mesh> _boxes = [];

    /// <summary>When set, loading goes on without models that are missing or cannot be read and lists them here: the path in the component and the reason (the editor, where they can be replaced).</summary>
    public Dictionary<string, string>? Broken { get; init; }

    internal Scene Model(string path, TextWriter log)
    {
        var info = new FileInfo(path);
        if (_models.TryGetValue(path, out var known) && known.Write == info.LastWriteTimeUtc && known.Length == info.Length)
            return known.Model ?? throw new InvalidDataException(known.Error);
        try
        {
            var model = GltfLoader.Load(path, log);
            _models[path] = (info.LastWriteTimeUtc, info.Length, model, "");
            return model;
        }
        catch (Exception e) when (Broken != null && e is not OutOfMemoryException)
        {
            // Not read again with every step of a drag.
            _models[path] = (info.LastWriteTimeUtc, info.Length, null, e.Message);
            throw;
        }
    }

    internal Mesh Box(Vector3 size)
    {
        if (_boxes.TryGetValue(size, out var mesh))
            return mesh;
        // Dragging a size makes a new mesh per step; only the current ones are worth keeping.
        if (_boxes.Count >= 1024)
            _boxes.Clear();
        mesh = BuiltinScenes.Box("box", size * -0.5f, size * 0.5f);
        _boxes.Add(size, mesh);
        return mesh;
    }
}
