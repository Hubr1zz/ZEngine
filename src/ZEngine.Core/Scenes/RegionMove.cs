using System.Numerics;

namespace ZEngine.Core.Scenes;

/// <summary>
/// Moves an entity from the file of one region to that of another. Names are unique in the whole world, so references to it
/// stay valid. Changes the two <see cref="SceneFile"/>s in memory only; compose again afterwards, and save both.
/// </summary>
public static class RegionMove
{
    /// <summary>
    /// Moves <paramref name="entityId"/> and everything that hangs on it to <paramref name="target"/>, with comments,
    /// overrides and <c>@tuned</c> marks. An entity that hangs on one that stays is taken off it and keeps its place in the
    /// world. Throws and changes nothing when the entity is a region, comes out of a prefab, is already there, or its place
    /// cannot be written as position, rotation and scale.
    /// </summary>
    /// <param name="scene">The world composed from the two files as they are now (gives the entity's place).</param>
    /// <returns>Ids of the moved entities, the given one first.</returns>
    public static IReadOnlyList<string> Move(ComposedScene scene, string entityId, SceneFile target)
    {
        var entity = scene.Find(entityId) ?? throw new KeyNotFoundException($"the scene has no entity '{entityId}'");
        if (entity.Source.Child.Length > 0)
            throw new ArgumentException($"{entityId} comes out of a prefab; move {entity.Source.Source.Id}", nameof(entityId));
        var source = entity.Source.File;
        if (source == target)
            throw new ArgumentException($"{entityId} is already in {target.Path}", nameof(target));
        if (!scene.Files.Contains(target))
            throw new ArgumentException($"{target.Path} is not part of the composed world", nameof(target));
        var moved = WithDescendants(source, entityId);
        foreach (var id in moved)
        {
            if (target.Find(id) != null)
                throw new ArgumentException($"{target.Path} already has '{id}'", nameof(target));
            if (scene.Find(id)!.Has<RegionComponent>())
                throw new ArgumentException($"{id} is the region of {source.Path} and stays in it", nameof(entityId));
        }
        TransformComponent? place = null;
        if (entity.Parent != null)
            place = Decompose(entity);
        foreach (var id in moved)
        {
            var written = source.Get(id);
            source.RemoveEntity(id);
            target.Insert(written);
        }
        if (place is not { } world)
            return moved;
        target.SetParent(entityId, null);
        foreach (var (field, text) in target.Registry.Get<TransformComponent>().Write(world))
        {
            var path = new FieldPath("", SceneNames.TransformId, field);
            var values = target.Get(entityId).MutableValues;
            values[path] = (values.GetValueOrDefault(path) ?? new SceneValue(text)) with { Text = text };
        }
        return moved;
    }

    private static List<string> WithDescendants(SceneFile file, string entityId)
    {
        var found = new List<string> { entityId };
        for (var i = 0; i < found.Count; i++)
            found.AddRange(file.Entities.Where(entity => entity.Parent != null && SceneNames.FileEntityOf(entity.Parent.Text) == found[i]).Select(entity => entity.Id));
        return found;
    }

    private static TransformComponent Decompose(ComposedEntity entity)
    {
        var place = Matrix4x4.Decompose(entity.World, out var scale, out var rotation, out var position) ? new TransformComponent { Position = position, Rotation = Angles(rotation), Scale = scale } : default;
        var matrix = place.Matrix;
        for (var i = 0; i < 16; i++)
        {
            if (MathF.Abs(matrix[i / 4, i % 4] - entity.World[i / 4, i % 4]) > 1e-3f * MathF.Max(1f, MathF.Abs(entity.World[i / 4, i % 4])))
                throw new InvalidOperationException($"{entity.Id} is sheared by its parents (rotation under uneven scale), so its place in the world cannot be written as position, rotation and scale");
        }
        return place;
    }

    /// <summary>Pitch, yaw and roll in degrees of <see cref="TransformComponent.Rotation"/>.</summary>
    private static Vector3 Angles(Quaternion rotation)
    {
        var matrix = Matrix4x4.CreateFromQuaternion(rotation);
        var pitch = MathF.Asin(Math.Clamp(-matrix.M32, -1f, 1f));
        // Looking straight up or down, yaw and roll turn about the same axis: all of it goes into yaw.
        if (MathF.Abs(matrix.M32) > 0.99999f)
            return new Vector3(pitch, MathF.Atan2(-matrix.M13, matrix.M11), 0f) * MathUtil.RadToDeg;
        return new Vector3(pitch, MathF.Atan2(matrix.M31, matrix.M33), MathF.Atan2(matrix.M12, matrix.M22)) * MathUtil.RadToDeg;
    }
}
