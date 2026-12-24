#if DEBUG
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>Editor (development builds): swaps the scene while the renderer keeps its passes and buffers.</summary>
public sealed unsafe partial class SceneResources
{
    /// <summary>Whether the buffers made for the first scene hold <paramref name="scene"/> too (mesh pool and slots grow on their own).</summary>
    internal bool Fits(Scene scene) => (ulong)(scene.Materials.Count * sizeof(GpuMaterial)) <= MaterialBufferSize;

    /// <summary>
    /// Makes <paramref name="fresh"/> the drawn scene. Meshes and textures both scenes share (the same objects, see
    /// <see cref="SceneCache"/>) keep their pool ranges and GPU copies; the rest is uploaded or released. The instance
    /// slots, runs and material bind groups are made anew (<see cref="MeshDrawResources.LoadStatic"/>). Throws
    /// <see cref="MeshPoolFullException"/> before anything changed when the meshes are too large for the pool.
    /// </summary>
    internal void Replace(Scene fresh)
    {
        MeshPool.Require(fresh.Meshes, _gpu.MaxBufferSize);
        var meshes = new Dictionary<Mesh, MeshRange>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < _ranges.Count; i++)
        {
            foreach (var (level, mesh) in Scene.Meshes[i].Levels().Index())
                meshes.TryAdd(mesh, RangeOf(i, level));
        }
        // Unused ranges go back first, so new meshes can take their room.
        var usedMeshes = new HashSet<Mesh>(fresh.Meshes.SelectMany(mesh => mesh.Levels()), ReferenceEqualityComparer.Instance);
        foreach (var (mesh, range) in meshes)
        {
            if (!usedMeshes.Contains(mesh))
                Pool.Free(range);
        }
        var textures = new Dictionary<TextureImage, GpuTexture>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < _textures.Count; i++)
            textures.TryAdd(Scene.Textures[i], _textures[i]);
        meshes = meshes.Where(pair => usedMeshes.Contains(pair.Key)).ToDictionary(ReferenceEqualityComparer.Instance);
        try
        {
            AddRanges(fresh, meshes);
        }
        catch (MeshPoolFullException) when (Scene.Streamed == null)
        {
            // Room enough, but in pieces: a new pool of exactly these meshes.
            Pool.Dispose();
            Pool = new MeshPool(_gpu, fresh.Meshes);
            AddRanges(fresh, new Dictionary<Mesh, MeshRange>(ReferenceEqualityComparer.Instance));
        }
        _textures.Clear();
        foreach (var image in fresh.Textures)
        {
            if (!textures.TryGetValue(image, out var uploaded))
            {
                uploaded = Upload(_gpu, image);
                textures.Add(image, uploaded);
            }
            _textures.Add(uploaded);
        }
        var usedTextures = new HashSet<TextureImage>(fresh.Textures, ReferenceEqualityComparer.Instance);
        foreach (var (image, uploaded) in textures)
        {
            if (!usedTextures.Contains(image))
                uploaded.Dispose();
        }
        var materials = new GpuMaterial[fresh.Materials.Count];
        for (var i = 0; i < materials.Length; i++)
            materials[i] = ToGpu(fresh.Materials[i]);
        if (materials.Length > 0)
            _gpu.Write<GpuMaterial>(MaterialBuffer, 0, materials);
        Palette.Upload(fresh.PaletteOpen, fresh.PaletteClosed, fresh.RegionPalettes);
        Scene = fresh;
        Draws.LoadStatic();
    }
}
#endif
