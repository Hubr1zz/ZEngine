using System.Numerics;

namespace ZEngine.Core.Scenes;

/// <summary>Place of an entity relative to its parent (or the world). Rotation: turn about Z, then X, then Y, so (x, y, 0) is pitch and yaw; looking along -Z.</summary>
[Component("transform", Hint = "位置、旋转和缩放，相对父实体")]
public record struct TransformComponent()
{
    [Field("position", Unit = "m", Hint = "相对父实体的位置")]
    public Vector3 Position = Vector3.Zero;

    [Field("rotation", Unit = "deg", Hint = "x 俯仰，y 偏航，z 翻滚；全为 0 时朝 -Z")]
    public Vector3 Rotation = Vector3.Zero;

    [Field("scale", Hint = "各轴缩放")]
    public Vector3 Scale = Vector3.One;

    public readonly Quaternion Orientation => Quaternion.CreateFromYawPitchRoll(float.DegreesToRadians(Rotation.Y), float.DegreesToRadians(Rotation.X), float.DegreesToRadians(Rotation.Z));

    /// <summary>Row-vector matrix: scale, then rotation, then translation.</summary>
    public readonly Matrix4x4 Matrix
    {
        get
        {
            var matrix = Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateFromQuaternion(Orientation);
            matrix.Translation = Position;
            return matrix;
        }
    }
}

/// <summary>
/// The region a scene file holds (D14): its bounds, centred on the transform of its entity. One per file; other modules hang
/// their own region properties on the same entity as further components. Read by <see cref="RegionMap"/> and streaming.
/// </summary>
[Component("region", Hint = "区域边界，中心在本实体的位置")]
public record struct RegionComponent()
{
    [Field("size", Unit = "m", Min = 0, Hint = "边界盒的边长")]
    public Vector3 Size = new(32f, 16f, 32f);

    [Field("view_distance", Unit = "m", Min = 0, Hint = "视距：相机离本区域的内容多近时加载它的画面")]
    public float ViewDistance = 64f;

    [Field("far_only", Hint = "只做远景：只有画面，模拟不加载它的碰撞")]
    public bool FarOnly = false;
}
