using System.Collections.Immutable;
using System.Numerics;

namespace ZEngine.Animation;

/// <summary>A bone: name (for debugging and tools), parent index (-1 for none) and drawing radius in meters.</summary>
public readonly record struct BoneDef(string Name, int Parent, float Radius);

/// <summary>Fixed list of bones. A <see cref="Pose"/> for this skeleton has one transform per bone, in the same order.</summary>
public sealed class Skeleton
{
    public Skeleton(IEnumerable<BoneDef> bones)
    {
        Bones = [.. bones];
    }

    public ImmutableArray<BoneDef> Bones { get; }

    public int Count => Bones.Length;

    public int IndexOf(string name)
    {
        for (var i = 0; i < Bones.Length; i++)
        {
            if (Bones[i].Name == name)
                return i;
        }
        return -1;
    }
}

/// <summary>
/// Flat pose (P2): one world-space transform per bone, stored as parallel arrays. A bone starts at its position, points
/// along its local +Z for its length, and has local +Y as its up. No hierarchy is evaluated: nodes read and write world
/// transforms directly, so any node can be inserted anywhere in a graph.
/// </summary>
public sealed class Pose
{
    public Pose(int count)
    {
        Positions = new Vector3[count];
        Rotations = new Quaternion[count];
        Lengths = new float[count];
        Array.Fill(Rotations, Quaternion.Identity);
    }

    public Vector3[] Positions { get; }

    public Quaternion[] Rotations { get; }

    public float[] Lengths { get; }

    public int Count => Positions.Length;

    public Vector3 Forward(int bone) => Vector3.Transform(Vector3.UnitZ, Rotations[bone]);

    public Vector3 UpOf(int bone) => Vector3.Transform(Vector3.UnitY, Rotations[bone]);

    public Vector3 End(int bone) => Positions[bone] + Forward(bone) * Lengths[bone];

    /// <summary>Makes <paramref name="bone"/> span <paramref name="start"/> to <paramref name="end"/>, with its up as close to <paramref name="up"/> as possible.</summary>
    public void SetSegment(int bone, Vector3 start, Vector3 end, Vector3 up)
    {
        var delta = end - start;
        var length = delta.Length();
        Positions[bone] = start;
        Lengths[bone] = length;
        if (length > 1e-6f)
            Rotations[bone] = PoseMath.LookRotation(delta / length, up);
    }

    public void CopyTo(Pose target)
    {
        Positions.CopyTo(target.Positions, 0);
        Rotations.CopyTo(target.Rotations, 0);
        Lengths.CopyTo(target.Lengths, 0);
    }

    /// <summary>Per-bone blend for drawing between two ticks: positions and lengths linearly, rotations by slerp.</summary>
    public static void Lerp(Pose from, Pose to, float t, Pose result)
    {
        for (var i = 0; i < result.Count; i++)
        {
            result.Positions[i] = Vector3.Lerp(from.Positions[i], to.Positions[i], t);
            result.Rotations[i] = Quaternion.Slerp(from.Rotations[i], to.Rotations[i], t);
            result.Lengths[i] = from.Lengths[i] + (to.Lengths[i] - from.Lengths[i]) * t;
        }
    }
}

public static class PoseMath
{
    /// <summary>Rotation taking local +Z to <paramref name="forward"/> (unit) and local +Y as close as possible to <paramref name="up"/>.</summary>
    public static Quaternion LookRotation(Vector3 forward, Vector3 up)
    {
        var x = Vector3.Cross(up, forward);
        if (x.LengthSquared() < 1e-10f)
            x = Vector3.Cross(MathF.Abs(forward.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX, forward);
        x = Vector3.Normalize(x);
        var y = Vector3.Cross(forward, x);
        var basis = new Matrix4x4(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, forward.X, forward.Y, forward.Z, 0f, 0f, 0f, 0f, 1f);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(basis));
    }

    /// <summary>Unit vector <paramref name="from"/> turned toward unit vector <paramref name="to"/> by at most <paramref name="maxAngle"/> radians.</summary>
    public static Vector3 RotateToward(Vector3 from, Vector3 to, float maxAngle)
    {
        var angle = MathF.Acos(Math.Clamp(Vector3.Dot(from, to), -1f, 1f));
        if (angle <= maxAngle)
            return to;
        var axis = Vector3.Cross(from, to);
        if (axis.LengthSquared() < 1e-12f)
            axis = Vector3.Cross(from, MathF.Abs(from.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX);
        return Vector3.Normalize(Vector3.Transform(from, Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), maxAngle)));
    }

    public static Vector3 SafeNormalize(Vector3 value, Vector3 fallback)
    {
        var length = value.Length();
        if (!(length > 1e-6f))
            return fallback;
        return value / length;
    }
}
