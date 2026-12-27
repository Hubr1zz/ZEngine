using System.Numerics;

namespace ZEngine.Render;

/// <summary>
/// Camera of a planar reflection in the horizontal plane y = level. The world mirrored in the plane is seen by the main camera
/// as the real world is by a camera mirrored in it. A mirrored camera would turn every triangle inside out, so its picture is
/// also flipped left to right: the two mirrorings make an ordinary (rigid) camera, and culling, facing, clusters and AO work
/// unchanged. The reader flips the picture back (u → 1 - u).
/// </summary>
public static class PlanarReflectionMath
{
    /// <summary>World → view of the mirrored camera, its picture flipped left to right. Rigid: determinant 1.</summary>
    public static Matrix4x4 View(Matrix4x4 view, float level) => Matrix4x4.CreateReflection(new Plane(Vector3.UnitY, -level)) * view * Matrix4x4.CreateScale(-1f, 1f, 1f);

    public static Vector3 Mirror(Vector3 point, float level) => point with { Y = 2f * level - point.Y };

    /// <summary>
    /// Part of the picture (-1..1, y up) the box <paramref name="min"/>..<paramref name="max"/> can cover, widened by
    /// <paramref name="margin"/>; the whole picture when the box reaches behind the camera. False when it is out of the picture.
    /// </summary>
    public static bool TryCover(Vector3 min, Vector3 max, in Matrix4x4 viewProj, Vector2 margin, out Vector2 low, out Vector2 high)
    {
        low = new Vector2(float.MaxValue);
        high = new Vector2(float.MinValue);
        // How many corners are outside each side; all eight outside one side = out of the picture, also behind the camera.
        int left = 0, right = 0, below = 0, above = 0, behind = 0;
        for (var corner = 0; corner < 8; corner++)
        {
            var point = new Vector3((corner & 1) == 0 ? min.X : max.X, (corner & 2) == 0 ? min.Y : max.Y, (corner & 4) == 0 ? min.Z : max.Z);
            var clip = Vector4.Transform(point, viewProj);
            var edge = (Vector2.One + margin) * clip.W;
            left += clip.X < -edge.X ? 1 : 0;
            right += clip.X > edge.X ? 1 : 0;
            below += clip.Y < -edge.Y ? 1 : 0;
            above += clip.Y > edge.Y ? 1 : 0;
            if (clip.W <= 1e-4f)
            {
                behind++;
                continue;
            }
            var seen = new Vector2(clip.X, clip.Y) / clip.W;
            low = Vector2.Min(low, seen);
            high = Vector2.Max(high, seen);
        }
        if (behind == 8 || left == 8 || right == 8 || below == 8 || above == 8)
            return false;
        if (behind > 0)
        {
            low = -Vector2.One;
            high = Vector2.One;
            return true;
        }
        low = Vector2.Max(low - margin, -Vector2.One);
        high = Vector2.Min(high + margin, Vector2.One);
        return low.X < high.X && low.Y < high.Y;
    }

    /// <summary>Clip space → clip space in which <paramref name="low"/>..<paramref name="high"/> of the picture is all of it (for culling).</summary>
    public static Matrix4x4 Crop(Vector2 low, Vector2 high)
    {
        var scale = new Vector2(2f) / (high - low);
        var crop = Matrix4x4.CreateScale(scale.X, scale.Y, 1f);
        crop.M41 = -(low.X + high.X) * 0.5f * scale.X;
        crop.M42 = -(low.Y + high.Y) * 0.5f * scale.Y;
        return crop;
    }

    /// <summary>
    /// Oblique near plane (Lengyel, "Oblique View Frustum Depth Projection and Clipping"): <paramref name="viewProj"/> (row
    /// vectors, depth 0..1) with its depth replaced so that y = <paramref name="height"/> is the near plane, everything above
    /// it is kept and the farthest corner of the frustum has depth 1. False when no part of the frustum is above the plane.
    /// </summary>
    public static bool ClipBelow(ref Matrix4x4 viewProj, float height)
    {
        if (!Matrix4x4.Invert(viewProj, out var inverse))
            return false;
        var plane = new Vector4(0f, 1f, 0f, -height);
        var farthest = 0f;
        for (var corner = 0; corner < 4; corner++)
        {
            var clip = new Vector4((corner & 1) * 2f - 1f, (corner >> 1) * 2f - 1f, 1f, 1f);
            farthest = MathF.Max(farthest, Vector4.Dot(plane, Vector4.Transform(clip, inverse)));
        }
        if (farthest <= 0f)
            return false;
        plane /= farthest;
        viewProj.M13 = plane.X;
        viewProj.M23 = plane.Y;
        viewProj.M33 = plane.Z;
        viewProj.M43 = plane.W;
        return true;
    }
}
