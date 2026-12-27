using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Camera and culling of the planar reflection (water.reflection).</summary>
public sealed class PlanarReflectionTests
{
    private const float Level = 0.4f;
    private static readonly Vector3 Eye = new(1f, 2f, 3f);
    private static readonly Matrix4x4 View = Matrix4x4.CreateLookAt(Eye, new Vector3(-2f, 0.2f, -6f), Vector3.UnitY);
    private static readonly Matrix4x4 Projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, 1.6f, 0.05f, 1000f);

    private static Vector3 Project(Vector3 point, in Matrix4x4 viewProj)
    {
        var clip = Vector4.Transform(point, viewProj);
        return new Vector3(clip.X, clip.Y, clip.Z) / clip.W;
    }

    [Fact]
    public void MirroredCameraIsRigidAndStandsAtTheMirroredEye()
    {
        var view = PlanarReflectionMath.View(View, Level);
        Assert.Equal(1f, view.GetDeterminant(), 4);
        Assert.True(Vector3.Transform(PlanarReflectionMath.Mirror(Eye, Level), view).Length() < 1e-4f);
    }

    [Fact]
    public void PointsAppearWhereTheirMirrorImageIsFlippedLeftToRight()
    {
        var reflected = PlanarReflectionMath.View(View, Level) * Projection;
        foreach (var point in new Vector3[] { new(-1f, 1.5f, -3f), new(-3f, 0.5f, -5f), new(0f, 3f, -8f) })
        {
            var seen = Project(point, reflected);
            var image = Project(PlanarReflectionMath.Mirror(point, Level), View * Projection);
            Assert.Equal(-image.X, seen.X, 4);
            Assert.Equal(image.Y, seen.Y, 4);
            Assert.Equal(image.Z, seen.Z, 4);
        }
    }

    [Fact]
    public void ClippingKeepsThePictureAndCutsWhatIsUnderTheWater()
    {
        var full = PlanarReflectionMath.View(View, Level) * Projection;
        var clipped = full;
        Assert.True(PlanarReflectionMath.ClipBelow(ref clipped, Level));
        var above = new Vector3(-1f, 0.6f, -3f);
        var kept = Project(above, clipped);
        Assert.Equal(Project(above, full).X, kept.X, 4);
        Assert.Equal(Project(above, full).Y, kept.Y, 4);
        Assert.InRange(kept.Z, 0f, 1f);
        Assert.True(Project(above with { Y = 0.2f }, clipped).Z < 0f);
        // Farther along the same ray is deeper.
        var eye = PlanarReflectionMath.Mirror(Eye, Level);
        Assert.True(Project(eye + (above - eye) * 2f, clipped).Z > kept.Z);
    }

    [Fact]
    public void WaterBehindOrBesideTheCameraIsNotSeen()
    {
        var viewProj = View * Projection;
        var half = new Vector3(1f, 0.1f, 1f);
        var forward = Vector3.Normalize(new Vector3(-2f, 0.2f, -6f) - Eye);
        Assert.False(PlanarReflectionMath.TryCover(Eye - forward * 5f - half, Eye - forward * 5f + half, viewProj, Vector2.Zero, out _, out _));
        var beside = Eye + Vector3.Cross(forward, Vector3.UnitY) * 40f + forward * 5f;
        Assert.False(PlanarReflectionMath.TryCover(beside - half, beside + half, viewProj, Vector2.Zero, out _, out _));
    }

    [Fact]
    public void WaterAroundTheCameraCoversTheWholePicture()
    {
        var half = new Vector3(20f, 0.5f, 20f);
        Assert.True(PlanarReflectionMath.TryCover(Eye - half, Eye + half, View * Projection, Vector2.Zero, out var low, out var high));
        Assert.Equal(-Vector2.One, low);
        Assert.Equal(Vector2.One, high);
    }

    [Fact]
    public void CroppedPictureHoldsEveryPointReflectedInTheWater()
    {
        var center = new Vector3(-1.5f, Level, -4.5f);
        var half = new Vector3(0.6f, 0f, 0.6f);
        Assert.True(PlanarReflectionMath.TryCover(center - half, center + half, View * Projection, Vector2.Zero, out var low, out var high));
        Assert.True(high.X - low.X < 1.9f && high.Y - low.Y < 1.9f);
        var mirrored = PlanarReflectionMath.View(View, Level) * Projection;
        var cropped = mirrored * PlanarReflectionMath.Crop(new Vector2(-high.X, low.Y), new Vector2(-low.X, high.Y));
        for (var i = 0; i < 25; i++)
        {
            var hit = center + half * new Vector3(i % 5 * 0.5f - 1f, 0f, i / 5 * 0.5f - 1f);
            var reflected = Vector3.Reflect(hit - Eye, Vector3.UnitY);
            var seen = Project(hit + reflected * 2f, cropped);
            Assert.InRange(seen.X, -1.0001f, 1.0001f);
            Assert.InRange(seen.Y, -1.0001f, 1.0001f);
        }
    }
}
