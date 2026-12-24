using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>Input for one camera update, already mapped from keys and mouse.</summary>
public readonly record struct CameraInput(Vector3 Move, float LookX, float LookY, bool Fast);

/// <summary>WASD + QE (down/up), Shift for speed, mouse look. Right-handed, Y up.</summary>
public sealed class FlyCamera
{
    private const float MaxPitch = 89f * MathUtil.DegToRad;
    private const float FastMultiplier = 4f;

    public FlyCamera(CameraPose pose)
    {
        Position = pose.Position;
        Yaw = pose.Yaw;
        Pitch = pose.Pitch;
    }

    public Vector3 Position { get; set; }

    public float Yaw { get; set; }

    public float Pitch { get; set; }

    public CameraPose Pose => new(Position, Yaw, Pitch);

    public Vector3 Forward => MathUtil.ForwardFromYawPitch(Yaw, Pitch);

    /// <param name="input">Move: x = right, y = up, z = forward, each -1..1. Look in pixels.</param>
    public void Update(in CameraInput input, float deltaSeconds, float speed, float sensitivity)
    {
        Yaw -= input.LookX * sensitivity;
        Pitch = Math.Clamp(Pitch - input.LookY * sensitivity, -MaxPitch, MaxPitch);
        if (input.Move == Vector3.Zero)
            return;
        var forward = Forward;
        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        var step = speed * deltaSeconds;
        if (input.Fast)
            step *= FastMultiplier;
        var direction = right * input.Move.X + Vector3.UnitY * input.Move.Y + forward * input.Move.Z;
        Position += Vector3.Normalize(direction) * step;
    }

    public static Matrix4x4 View(CameraPose pose)
    {
        var forward = MathUtil.ForwardFromYawPitch(pose.Yaw, pose.Pitch);
        return Matrix4x4.CreateLookAt(pose.Position, pose.Position + forward, Vector3.UnitY);
    }
}
