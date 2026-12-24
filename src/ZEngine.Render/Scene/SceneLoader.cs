using System.Globalization;
using System.Numerics;
using System.Text;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Render;

/// <summary>
/// Turns the rendering components of a <see cref="ComposedScene"/> into the renderer's <see cref="Scene"/>: models, boxes,
/// field, lights and cameras. Entities are taken in ordinal id order, so the same text always gives the same scene. What
/// needs the render parameters too (dressing, moisture, particles, puddles) reads <see cref="Scene.Source"/> later.
/// </summary>
public static class SceneLoader
{
    /// <param name="assetRoot">Folder that asset paths in components are relative to (the repository root).</param>
    /// <param name="cache">Models and meshes to share with other loads, or null.</param>
    public static Scene Load(ComposedScene source, string assetRoot, TextWriter log, SceneCache? cache = null)
    {
        var path = source.Files[0].Path;
        var scene = NewScene(source, assetRoot);
        cache ??= new SceneCache();
        AddModels(scene, source, cache, log);
        AddBoxes(scene, source, cache);
        scene.PlacedMeshes = scene.Meshes.Count;
        scene.PlacedMaterials = scene.Materials.Count;
        scene.PlacedTextures = scene.Textures.Count;
        FieldScene.Add(scene, source, scene.ResolveAsset, log);
        scene.FieldInstances = scene.Instances.Count - scene.PlacedInstances;
        scene.NoteFixed();
        scene.Lights.AddRange(ReadLights(source));
        if (scene.Lights.Count > Scene.MaxLights)
            log.WriteLine($"scene: {scene.Lights.Count} lights, only the first {Scene.MaxLights} are used");
        AddCameras(scene, source);
        scene.AppendSource(Encoding.UTF8.GetBytes(BakeText(scene)));
        log.WriteLine($"scene: {path}: {source.Entities.Count} entities, {scene.Instances.Count} instances, {scene.Lights.Count} light(s), cameras=[{string.Join(", ", scene.Cameras.Select((camera, index) => $"{index}:{camera.Name}"))}]");
        return scene;
    }

    /// <summary>
    /// The scene after an edit of its text: models, boxes, lights and cameras come from <paramref name="source"/>, everything
    /// built once (field, dressing, rain map, weathering) is taken over from <paramref name="previous"/>. Null when the edit
    /// touches one of those or moves their place in the material list, so only <see cref="Load"/> gives the right result.
    /// Particles and rain keep showing the previous text; the caller compares <see cref="ParticleText"/> and decides when to
    /// renew them. <see cref="Scene.SourceHash"/> is not set.
    /// </summary>
    public static Scene? Update(ComposedScene source, Scene previous, SceneCache cache, TextWriter log)
    {
        if (previous.Source == null || FixedText(source) != FixedText(previous.Source))
            return null;
        var scene = NewScene(source, previous.AssetRoot);
        scene.PaletteOpen = previous.PaletteOpen;
        scene.PaletteClosed = previous.PaletteClosed;
        scene.RegionPalettes = previous.RegionPalettes;
        AddModels(scene, source, cache, log);
        AddBoxes(scene, source, cache);
        scene.PlacedMeshes = scene.Meshes.Count;
        scene.PlacedMaterials = scene.Materials.Count;
        scene.PlacedTextures = scene.Textures.Count;
        if (!TryTakeFixed(scene, previous))
            return null;
        scene.Lights.AddRange(ReadLights(source));
        AddCameras(scene, source);
        return scene;
    }

    /// <summary>Text of the components whose result is built once per renderer.</summary>
    private static string FixedText(ComposedScene source) => source.ContentText("heightfield", "grass", "grass_sheet", "water", "mover", "dressing", "moisture_source", "puddle_mask");

    /// <summary>Text of everything <see cref="Scene.Particles"/> is read from.</summary>
    public static string ParticleText(ComposedScene source) => source.ContentText("emitter", "wind_volume", "particle_collider");

    private static bool TryTakeFixed(Scene scene, Scene previous)
    {
        scene.Particles = previous.Particles;
        scene.Rain = previous.Rain;
        if (previous.Field == null && previous.DrawInstances.Count == 0 && previous.Decals.Count == 0 && previous.Weathering == null && previous.Moisture == null)
            return true;
        if (scene.PlacedMaterials != previous.PlacedMaterials || scene.PlacedTextures != previous.PlacedTextures)
            return false;
        for (var i = 0; i < scene.PlacedMaterials; i++)
        {
            if (scene.Materials[i].Name != previous.Materials[i].Name)
                return false;
            scene.Materials[i] = scene.Materials[i] with { Weather = previous.Materials[i].Weather };
        }
        scene.Materials.AddRange(previous.Materials.Skip(previous.PlacedMaterials).Take(previous.FixedMaterials));
        scene.Textures.AddRange(previous.Textures.Skip(previous.PlacedTextures).Take(previous.FixedTextures));
        scene.Meshes.AddRange(previous.Meshes.Skip(previous.PlacedMeshes).Take(previous.FixedMeshes));
        scene.NoteFixed();
        var shift = scene.Instances.Count - previous.PlacedInstances;
        foreach (var instance in previous.Instances.Skip(previous.PlacedInstances).Take(previous.FieldInstances))
            scene.Instances.Add(instance with { MeshIndex = instance.MeshIndex + scene.PlacedMeshes - previous.PlacedMeshes });
        scene.FieldInstances = previous.FieldInstances;
        scene.Movers.AddRange(previous.Movers.Select(mover => mover with { Instance = mover.Instance + shift }));
        scene.DrawInstances.AddRange(previous.DrawInstances);
        scene.DrawInstanceBounds = previous.DrawInstanceBounds;
        scene.Field = previous.Field;
        scene.Grass = previous.Grass;
        scene.Water = previous.Water;
        scene.Decals.AddRange(previous.Decals);
        scene.DecalAtlas = previous.DecalAtlas;
        scene.Weathering = previous.Weathering;
        scene.Moisture = previous.Moisture;
        return true;
    }

    private static Scene NewScene(ComposedScene source, string assetRoot)
    {
        var path = source.Files[0].Path;
        return new Scene(Path.GetFileNameWithoutExtension(path)) { SourcePath = Path.GetFullPath(path), Source = source, AssetRoot = assetRoot };
    }

    /// <summary>The lights of the light components, each followed by its glow (<see cref="Light.IsGlow"/>) if it has one, in entity order (also used to reload them while the window runs).</summary>
    public static IEnumerable<Light> ReadLights(ComposedScene source)
    {
        foreach (var (entity, light) in source.Each<LightComponent>())
        {
            var range = light.Range > 0f ? light.Range : float.PositiveInfinity;
            var isScattered = light.ScatterIntensity > 0f && light.ScatterRadius > 0f;
            yield return new Light(light.Type, entity.Position, entity.Forward, light.Color, light.Intensity, range, light.InnerCone * MathUtil.DegToRad, light.OuterCone * MathUtil.DegToRad, light.Tint)
            {
                Name = entity.Name,
                VolIntensity = light.VolIntensity,
                VolRange = light.VolRange,
                BounceRow = light.BounceRow,
                FollowsSky = light.FollowSky,
                HasBeam = isScattered && light.Type != LightType.Directional,
            };
            if (!isScattered)
                continue;
            var center = entity.Position + entity.Forward * light.ScatterDistance;
            yield return new Light(LightType.Point, center, entity.Forward, light.Color, light.ScatterIntensity, light.ScatterRadius, 0f, 0f) { Name = entity.Name, VolIntensity = 0f, FollowsSky = light.FollowSky, IsGlow = true };
        }
    }

    private static void AddModels(Scene scene, ComposedScene source, SceneCache cache, TextWriter log)
    {
        var loaded = new Dictionary<string, (Scene Model, int FirstMesh, int FirstTexture)>(StringComparer.Ordinal);
        var materials = new Dictionary<(string Model, string File), int>();
        cache.Broken?.Clear();
        foreach (var (entity, component) in source.Each<ModelComponent>())
        {
            string path;
            Scene model;
            try
            {
                path = scene.ResolveAsset(component.Source);
                model = cache.Model(path, log);
            }
            catch (Exception e) when (cache.Broken != null && e is not OutOfMemoryException)
            {
                cache.Broken[component.Source] = e.Message;
                continue;
            }
            if (!loaded.TryGetValue(path, out var part))
            {
                part = (model, scene.Meshes.Count, scene.Textures.Count);
                loaded.Add(path, part);
                scene.AppendSource(model.SourceHash);
                scene.Meshes.AddRange(model.Meshes);
                scene.Textures.AddRange(model.Textures);
            }
            var file = entity.Source.File.Path;
            if (!materials.TryGetValue((path, file), out var firstMaterial))
            {
                firstMaterial = scene.Materials.Count;
                materials.Add((path, file), firstMaterial);
                scene.Materials.AddRange(model.Materials.Select(material => Shift(material, part.FirstTexture)));
                scene.MaterialFiles.AddRange(Enumerable.Repeat(file, model.Materials.Count));
            }
            var world = entity.World;
            scene.InstanceOwners.AddRange(Enumerable.Repeat(entity.Id, part.Model.Instances.Count));
            foreach (var instance in part.Model.Instances)
                scene.Instances.Add(new MeshInstance(part.FirstMesh + instance.MeshIndex, Place(instance.World, world), instance.BaseColor, firstMaterial + instance.MaterialIndex));
            if (component.Lights)
                scene.Lights.AddRange(part.Model.Lights.Select(light => Place(light, world)));
            if (component.Cameras)
                scene.Cameras.AddRange(part.Model.Cameras.Select(camera => new NamedCamera(camera.Name, Place(camera.Pose, world))));
        }
    }

    private static void AddBoxes(Scene scene, ComposedScene source, SceneCache cache)
    {
        var meshes = new Dictionary<Vector3, int>();
        foreach (var (entity, box) in source.Each<BoxComponent>())
        {
            if (!meshes.TryGetValue(box.Size, out var mesh))
            {
                mesh = scene.Meshes.Count;
                meshes.Add(box.Size, mesh);
                scene.Meshes.Add(cache.Box(box.Size));
            }
            var file = entity.Source.File.Path;
            var material = box.Material.Length == 0 ? scene.DefaultMaterialIndex() : FindMaterial(scene, box.Material, file);
            if (material < 0)
            {
                material = scene.Materials.Count;
                scene.Materials.Add(new Material(box.Material, 0, 0f, Vector3.One, false));
                scene.MaterialFiles.Add(file);
            }
            // The engine's default material was just added.
            if (scene.MaterialFiles.Count < scene.Materials.Count)
                scene.MaterialFiles.Add(null);
            scene.Instances.Add(new MeshInstance(mesh, entity.World, Vector4.One, material));
            scene.InstanceOwners.Add(entity.Id);
        }
    }

    private static int FindMaterial(Scene scene, string name, string file)
    {
        for (var i = 0; i < scene.Materials.Count; i++)
        {
            if (scene.Materials[i].Name == name && scene.MaterialFiles[i] == file)
                return i;
        }
        return -1;
    }

    /// <summary>The cameras of the camera components; the one marked default becomes <see cref="Scene.Camera"/>.</summary>
    public static void AddCameras(Scene scene, ComposedScene source)
    {
        ComposedEntity? defaultCamera = null;
        foreach (var (entity, camera) in source.Each<CameraComponent>())
        {
            var (yaw, pitch) = entity.YawPitch;
            var pose = new CameraPose(entity.Position, yaw * MathUtil.DegToRad, pitch * MathUtil.DegToRad);
            scene.Cameras.Add(new NamedCamera(entity.Name, pose));
            if (!camera.Default)
                continue;
            if (defaultCamera != null)
                throw new FormatException($"{entity.Id} and {defaultCamera.Id} are both the default camera");
            defaultCamera = entity;
            scene.Camera = pose;
        }
    }

    /// <summary>What the light bake depends on besides the files already hashed and the lights (<see cref="ProbeCache.LightKey"/>): where the meshes stand.</summary>
    private static string BakeText(Scene scene)
    {
        var text = new StringBuilder();
        foreach (var instance in scene.Instances)
            text.Append(CultureInfo.InvariantCulture, $"mesh {instance.MeshIndex} {scene.Meshes[instance.MeshIndex].BoundsMin} {scene.Meshes[instance.MeshIndex].BoundsMax} {scene.Materials[instance.MaterialIndex].Name} {FieldText.Format(instance.World)}\n");
        return text.ToString();
    }

    private static Material Shift(Material material, int firstTexture) => material with
    {
        BaseColorTexture = Shift(material.BaseColorTexture, firstTexture),
        NormalTexture = Shift(material.NormalTexture, firstTexture),
        OcclusionTexture = Shift(material.OcclusionTexture, firstTexture),
        MetallicRoughnessTexture = Shift(material.MetallicRoughnessTexture, firstTexture),
    };

    private static int Shift(int texture, int first) => texture < 0 ? texture : texture + first;

    private static Matrix4x4 Place(Matrix4x4 local, Matrix4x4 world) => world.IsIdentity ? local : local * world;

    private static Light Place(Light light, Matrix4x4 world)
    {
        if (world.IsIdentity)
            return light;
        return light with { Position = Vector3.Transform(light.Position, world), Direction = Vector3.Normalize(Vector3.TransformNormal(light.Direction, world)) };
    }

    private static CameraPose Place(CameraPose pose, Matrix4x4 world)
    {
        if (world.IsIdentity)
            return pose;
        var (yaw, pitch) = MathUtil.YawPitchFromForward(Vector3.TransformNormal(MathUtil.ForwardFromYawPitch(pose.Yaw, pose.Pitch), world));
        return new CameraPose(Vector3.Transform(pose.Position, world), yaw, pitch);
    }
}
