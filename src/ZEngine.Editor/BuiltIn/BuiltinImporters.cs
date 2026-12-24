using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

internal sealed class ModelImporter : IAssetImporter
{
    public string Extensions => ".glb .gltf";

    public string Group => "模型";

    public UiIcon Icon => UiIcon.Model;

    public string Place(SceneEdit edit, AssetFile file, Matrix4x4 world)
    {
        var id = edit.Add(SceneEdit.ToName(file.Name), null, world);
        edit.Set(id, "model", "source", file.Path, human: false);
        // In a world only what has a collider holds anything up, and rooms are built from models.
        if (edit.IsWorld)
            edit.Set(id, "collider", "shape", "model", human: false);
        return id;
    }
}

internal sealed class PrefabImporter : IAssetImporter
{
    public string Extensions => SceneFile.PrefabExtension;

    public string Group => "预制体";

    public UiIcon Icon => UiIcon.Prefab;

    public string Place(SceneEdit edit, AssetFile file, Matrix4x4 world) => edit.AddInstance(SceneFile.PrefabIdOf(file.Path), null, world);
}

internal sealed class ParticleImporter : IAssetImporter
{
    public string Extensions => ".particle";

    public string Group => "粒子";

    public UiIcon Icon => UiIcon.Particles;

    public float Clearance => 1f;

    public string Place(SceneEdit edit, AssetFile file, Matrix4x4 world)
    {
        var id = edit.Add(SceneEdit.ToName(file.Name), null, world);
        edit.Set(id, "emitter", "type", file.Path, human: false);
        return id;
    }
}
