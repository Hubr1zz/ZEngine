using System.Numerics;

namespace ZEngine.Core;

public static class MathUtil
{
    public const float DegToRad = MathF.PI / 180f;
    public const float RadToDeg = 180f / MathF.PI;

    public static float Clamp01(float value) => Math.Clamp(value, 0f, 1f);

    /// <summary>Unit forward vector for yaw/pitch in radians. Right-handed, Y up, yaw 0 looks down -Z.</summary>
    public static Vector3 ForwardFromYawPitch(float yaw, float pitch)
    {
        var cosPitch = MathF.Cos(pitch);
        return new Vector3(-MathF.Sin(yaw) * cosPitch, MathF.Sin(pitch), -MathF.Cos(yaw) * cosPitch);
    }

    /// <summary>Inverse of <see cref="ForwardFromYawPitch"/>; <paramref name="forward"/> need not be normalized.</summary>
    public static (float Yaw, float Pitch) YawPitchFromForward(Vector3 forward)
    {
        var direction = Vector3.Normalize(forward);
        var yaw = MathF.Atan2(-direction.X, -direction.Z);
        var pitch = MathF.Asin(Math.Clamp(direction.Y, -1f, 1f));
        return (yaw, pitch);
    }
}
