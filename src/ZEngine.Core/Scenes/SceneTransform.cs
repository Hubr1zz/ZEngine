using System.Numerics;

namespace ZEngine.Core.Scenes;

/// <summary>From matrices back to the <see cref="TransformComponent"/> people read: degrees, rounded so dragging does not write noise into the text.</summary>
public static class SceneTransform
{
    private const int PositionDecimals = 4;
    private const int RotationDecimals = 3;
    private const int ScaleDecimals = 4;

    /// <summary>The transform of a local matrix (shear is lost). Of the angles that mean the same, the ones closest to <paramref name="near"/>.</summary>
    public static TransformComponent FromMatrix(in Matrix4x4 matrix, in TransformComponent near)
    {
        var scale = new Vector3(Row(matrix, 0).Length(), Row(matrix, 1).Length(), Row(matrix, 2).Length());
        if (matrix.GetDeterminant() < 0f)
            scale.X = -scale.X;
        var rotation = near.Rotation;
        if (MathF.Min(MathF.Abs(scale.X), MathF.Min(scale.Y, scale.Z)) > 1e-6f)
            rotation = Nearest(Degrees(Row(matrix, 0) / scale.X, Row(matrix, 1) / scale.Y, Row(matrix, 2) / scale.Z), near.Rotation);
        return new TransformComponent { Position = Round(matrix.Translation, PositionDecimals), Rotation = Round(rotation, RotationDecimals), Scale = Round(scale, ScaleDecimals) };
    }

    /// <summary>The local matrix that puts an entity at <paramref name="world"/> below a parent.</summary>
    public static Matrix4x4 ToLocal(in Matrix4x4 world, in Matrix4x4? parent)
    {
        if (parent is not { } parentWorld)
            return world;
        if (!Matrix4x4.Invert(parentWorld, out var inverse))
            throw new InvalidOperationException("父物体的缩放是 0，没法摆放它下面的物体");
        return world * inverse;
    }

    /// <summary>The same place and orientation with scale 1 (shear is lost); where a handle stands.</summary>
    public static Matrix4x4 WithoutScale(in Matrix4x4 matrix)
    {
        var y = Row(matrix, 1);
        var z = Row(matrix, 2);
        if (Vector3.Cross(y, z).LengthSquared() < 1e-12f)
            return Matrix4x4.CreateTranslation(matrix.Translation);
        z = Vector3.Normalize(z);
        var x = Vector3.Normalize(Vector3.Cross(y, z));
        y = Vector3.Cross(z, x);
        return new Matrix4x4(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, z.X, z.Y, z.Z, 0f, matrix.M41, matrix.M42, matrix.M43, 1f);
    }

    private static Vector3 Row(in Matrix4x4 m, int row) => row switch
    {
        0 => new Vector3(m.M11, m.M12, m.M13),
        1 => new Vector3(m.M21, m.M22, m.M23),
        _ => new Vector3(m.M31, m.M32, m.M33),
    };

    /// <summary>Pitch, yaw and roll of orthonormal rows (roll, then pitch, then yaw).</summary>
    private static Vector3 Degrees(Vector3 x, Vector3 y, Vector3 z)
    {
        var sinPitch = Math.Clamp(-z.Y, -1f, 1f);
        var pitch = MathF.Asin(sinPitch);
        if (MathF.Abs(sinPitch) > 0.99999f)
            return new Vector3(float.RadiansToDegrees(pitch), float.RadiansToDegrees(MathF.Atan2(-x.Z, x.X)), 0f);
        return new Vector3(float.RadiansToDegrees(pitch), float.RadiansToDegrees(MathF.Atan2(z.X, z.Z)), float.RadiansToDegrees(MathF.Atan2(x.Y, y.Y)));
    }

    private static Vector3 Nearest(Vector3 angles, Vector3 near)
    {
        var same = Unwrap(angles, near);
        var flipped = Unwrap(new Vector3(180f - angles.X, angles.Y + 180f, angles.Z + 180f), near);
        return Vector3.DistanceSquared(flipped, near) < Vector3.DistanceSquared(same, near) - 1e-3f ? flipped : same;
    }

    private static Vector3 Unwrap(Vector3 angles, Vector3 near) => new(Unwrap(angles.X, near.X), Unwrap(angles.Y, near.Y), Unwrap(angles.Z, near.Z));

    private static float Unwrap(float angle, float near) => angle - 360f * MathF.Round((angle - near) / 360f);

    private static Vector3 Round(Vector3 value, int decimals) => new(Round(value.X, decimals), Round(value.Y, decimals), Round(value.Z, decimals));

    // The + 0f turns a negative zero into zero.
    private static float Round(float value, int decimals) => (float)Math.Round(value, decimals) + 0f;
}
