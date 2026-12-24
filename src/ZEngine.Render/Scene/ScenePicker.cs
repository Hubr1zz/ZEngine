using System.Numerics;

namespace ZEngine.Render;

/// <summary>Where a ray meets the scene. <paramref name="Owner"/> is the entity that placed the mesh, null for the ground of a field.</summary>
public readonly record struct SceneHit(int Instance, string? Owner, float Distance, Vector3 Position, Vector3 Normal);

/// <summary>Finds what the mouse points at, on the meshes as they are drawn (no physics needed, so every model can be picked).</summary>
public static class ScenePicker
{
    /// <summary>The nearest surface along a ray.</summary>
    /// <param name="ignore">Entities whose meshes do not count (the one being placed).</param>
    public static bool Raycast(Scene scene, Vector3 origin, Vector3 direction, out SceneHit hit, IReadOnlySet<string>? ignore = null)
    {
        hit = default;
        var nearest = float.MaxValue;
        var instances = scene.Instances;
        for (var i = 0; i < instances.Count; i++)
        {
            var owner = i < scene.InstanceOwners.Count ? scene.InstanceOwners[i] : null;
            if (owner != null && ignore != null && ignore.Contains(owner))
                continue;
            var instance = instances[i];
            var mesh = scene.Meshes[instance.MeshIndex];
            if (!Matrix4x4.Invert(instance.World, out var inverse))
                continue;
            // The direction keeps its length, so distances are the same in both spaces.
            var localOrigin = Vector3.Transform(origin, inverse);
            var localDirection = Vector3.TransformNormal(direction, inverse);
            if (!HitsBox(localOrigin, localDirection, mesh.BoundsMin, mesh.BoundsMax, nearest) || !HitsMesh(mesh, localOrigin, localDirection, ref nearest, out var localNormal))
                continue;
            var normal = Vector3.Normalize(Vector3.TransformNormal(localNormal, Matrix4x4.Transpose(inverse)));
            if (Vector3.Dot(normal, direction) > 0f)
                normal = -normal;
            hit = new SceneHit(i, owner, nearest, origin + direction * nearest, normal);
        }
        return nearest < float.MaxValue;
    }

    /// <summary>World bounds of the meshes of one entity, without its children; false when it has none.</summary>
    public static bool TryGetBounds(Scene scene, string owner, out Vector3 min, out Vector3 max)
    {
        min = new Vector3(float.MaxValue);
        max = new Vector3(float.MinValue);
        for (var i = 0; i < scene.InstanceOwners.Count; i++)
        {
            if (scene.InstanceOwners[i] == owner)
                AddBounds(scene, i, ref min, ref max);
        }
        return min.X <= max.X;
    }

    /// <summary>Grows a box by the world bounds of an instance.</summary>
    public static void AddBounds(Scene scene, int index, ref Vector3 min, ref Vector3 max)
    {
        var instance = scene.Instances[index];
        var mesh = scene.Meshes[instance.MeshIndex];
        for (var corner = 0; corner < 8; corner++)
        {
            var world = Vector3.Transform(Corner(mesh.BoundsMin, mesh.BoundsMax, corner), instance.World);
            min = Vector3.Min(min, world);
            max = Vector3.Max(max, world);
        }
    }

    /// <summary>Corner 0..7 of a box.</summary>
    public static Vector3 Corner(Vector3 min, Vector3 max, int corner) => new((corner & 1) == 0 ? min.X : max.X, (corner & 2) == 0 ? min.Y : max.Y, (corner & 4) == 0 ? min.Z : max.Z);

    private static bool HitsBox(Vector3 origin, Vector3 direction, Vector3 min, Vector3 max, float nearest)
    {
        var enter = 0f;
        var leave = nearest;
        for (var axis = 0; axis < 3; axis++)
        {
            if (MathF.Abs(direction[axis]) < 1e-12f)
            {
                if (origin[axis] < min[axis] || origin[axis] > max[axis])
                    return false;
                continue;
            }
            var first = (min[axis] - origin[axis]) / direction[axis];
            var second = (max[axis] - origin[axis]) / direction[axis];
            enter = MathF.Max(enter, MathF.Min(first, second));
            leave = MathF.Min(leave, MathF.Max(first, second));
        }
        // A flat mesh gives a box without thickness.
        return enter <= leave + 1e-4f;
    }

    // Möller–Trumbore, both sides of every triangle.
    private static bool HitsMesh(Mesh mesh, Vector3 origin, Vector3 direction, ref float nearest, out Vector3 normal)
    {
        normal = default;
        var found = false;
        var vertices = mesh.Vertices;
        var indices = mesh.Indices;
        for (var i = 0; i + 2 < indices.Length; i += 3)
        {
            var a = Position(vertices, indices[i]);
            var ab = Position(vertices, indices[i + 1]) - a;
            var ac = Position(vertices, indices[i + 2]) - a;
            var p = Vector3.Cross(direction, ac);
            var determinant = Vector3.Dot(ab, p);
            if (MathF.Abs(determinant) < 1e-12f)
                continue;
            var s = origin - a;
            var u = Vector3.Dot(s, p) / determinant;
            if (u is < 0f or > 1f)
                continue;
            var q = Vector3.Cross(s, ab);
            var v = Vector3.Dot(direction, q) / determinant;
            if (v < 0f || u + v > 1f)
                continue;
            var distance = Vector3.Dot(ac, q) / determinant;
            if (distance <= 0f || distance >= nearest)
                continue;
            nearest = distance;
            normal = Vector3.Cross(ab, ac);
            found = true;
        }
        return found;
    }

    private static Vector3 Position(float[] vertices, uint index)
    {
        var start = (int)index * Mesh.FloatsPerVertex;
        return new Vector3(vertices[start], vertices[start + 1], vertices[start + 2]);
    }
}
