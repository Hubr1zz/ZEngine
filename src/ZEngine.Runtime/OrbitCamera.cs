using System.Globalization;
using System.Numerics;
using Roslyn.Utilities;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>
/// The numbers of the third-person camera (docs/第三人称相机.md 第 4 节). The values here are the engine's defaults; a game
/// replaces any of them in <c>camera.params</c> of its asset folder (<see cref="FileName"/>), hot reloaded while playing.
/// </summary>
public readonly record struct OrbitCameraParams()
{
    /// <summary>Name of the file in the game's asset folder (<see cref="IGame.AssetRoot"/>).</summary>
    public const string FileName = "camera.params";

    private const float MaxPitchDegrees = 89f;

    /// <summary>From the point looked at to the camera (m).</summary>
    public float Distance { get; init; } = 2.5f;

    /// <summary>The point looked at is this far above the player's position (m).</summary>
    public float Height { get; init; } = 0.3f;

    /// <summary>Elevation of the camera above the point looked at when following starts (degrees; positive looks down on it).</summary>
    public float PitchStart { get; init; } = 20f;

    public float PitchMin { get; init; } = -10f;

    public float PitchMax { get; init; } = 60f;

    /// <summary>Degrees per pixel of a right-button drag; the default is the free camera's 0.003 rad.</summary>
    public float MouseSpeed { get; init; } = 0.17f;

    /// <summary>Degrees per second at full deflection of the look stick.</summary>
    public float StickSpeed { get; init; } = 150f;

    /// <summary>How fast the point looked at catches up with the player on the ground plane (1/s): the remaining gap shrinks by e^-rate each second.</summary>
    public float Follow { get; init; } = 10f;

    /// <summary>The same for the height; slower, so the bobbing of a walk does not shake the picture.</summary>
    public float FollowVertical { get; init; } = 4f;

    /// <summary>Kept between the camera and what blocks it (m).</summary>
    public float WallGap { get; init; } = 0.2f;

    /// <summary>How fast the camera moves back out once nothing blocks it (1/s); moving in is immediate.</summary>
    public float Return { get; init; } = 6f;

    /// <summary>
    /// The defaults with every key of <paramref name="file"/> applied. Throws <see cref="FormatException"/> starting with
    /// <c>name:line:</c> on an unknown key, a value that is no number or out of range, and limits that exclude the start.
    /// </summary>
    public static OrbitCameraParams Read(ParamFile file, string name)
    {
        var result = new OrbitCameraParams();
        foreach (var key in file.Keys)
        {
            if (!file.TryGetFloat(key, out var value) || !float.IsFinite(value))
                throw Error(name, file, key, "must be a number");
            result = key switch
            {
                "camera.distance" => result with { Distance = Checked(name, file, key, value, 0.1f, 100f) },
                "camera.height" => result with { Height = Checked(name, file, key, value, -10f, 10f) },
                "camera.pitch_start" => result with { PitchStart = Checked(name, file, key, value, -MaxPitchDegrees, MaxPitchDegrees) },
                "camera.pitch_min" => result with { PitchMin = Checked(name, file, key, value, -MaxPitchDegrees, MaxPitchDegrees) },
                "camera.pitch_max" => result with { PitchMax = Checked(name, file, key, value, -MaxPitchDegrees, MaxPitchDegrees) },
                "camera.mouse_speed" => result with { MouseSpeed = Checked(name, file, key, value, 0f, 10f) },
                "camera.stick_speed" => result with { StickSpeed = Checked(name, file, key, value, 0f, 1000f) },
                "camera.follow" => result with { Follow = Checked(name, file, key, value, 0.1f, 1000f) },
                "camera.follow_vertical" => result with { FollowVertical = Checked(name, file, key, value, 0.1f, 1000f) },
                "camera.wall_gap" => result with { WallGap = Checked(name, file, key, value, 0f, 10f) },
                "camera.return" => result with { Return = Checked(name, file, key, value, 0.1f, 1000f) },
                _ => throw Error(name, file, key, "is not a key of the third-person camera (docs/第三人称相机.md 第 4 节)"),
            };
        }
        if (result.PitchMin > result.PitchMax)
            throw new FormatException($"{name}: camera.pitch_min ({Text(result.PitchMin)}) is above camera.pitch_max ({Text(result.PitchMax)})");
        if (result.PitchStart < result.PitchMin || result.PitchStart > result.PitchMax)
            throw new FormatException($"{name}: camera.pitch_start ({Text(result.PitchStart)}) is outside camera.pitch_min..camera.pitch_max ({Text(result.PitchMin)}..{Text(result.PitchMax)})");
        return result;
    }

    private static float Checked(string name, ParamFile file, string key, float value, float min, float max)
    {
        if (value < min || value > max)
            throw Error(name, file, key, $"must be between {Text(min)} and {Text(max)}, got {Text(value)}");
        return value;
    }

    private static FormatException Error(string name, ParamFile file, string key, string message) => new($"{name}:{file.LineOf(key)}: '{key}' {message}");

    private static string Text(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>
/// The third-person camera of a play session (docs/第三人称相机.md): it circles a point just above the player at a fixed
/// distance, the person turns it (<see cref="Turn"/>), it never turns by itself, and it moves in front of whatever is
/// between it and the player (<see cref="Follow"/>). Presentation only: nothing of it is in the <see cref="World"/>; only
/// <see cref="Yaw"/> reaches the simulation, as the direction "forward" on the move stick means (<see cref="IInputSource.ViewYaw"/>).
/// </summary>
public sealed class OrbitCamera
{
    private Vector3 _focus;
    private float _distance;
    private bool _isPlaced;

    public OrbitCameraParams Params { get; set; } = new();

    /// <summary>Where the camera looks on the ground plane, in radians as in <see cref="CameraPose.Yaw"/>.</summary>
    public float Yaw { get; private set; }

    /// <summary>Elevation of the camera above the point looked at, in radians; the view's pitch is its negative.</summary>
    public float Pitch { get; private set; }

    /// <summary>Starts anew looking along <paramref name="yaw"/> at the starting elevation; the next <see cref="Follow"/> places it without easing.</summary>
    public void Reset(float yaw)
    {
        Yaw = yaw;
        Pitch = Params.PitchStart * MathUtil.DegToRad;
        _isPlaced = false;
    }

    /// <summary>The player is somewhere else (another creature): the next <see cref="Follow"/> goes there without easing. The direction stays.</summary>
    public void Jump() => _isPlaced = false;

    /// <summary>
    /// Turns by this frame's look input: <paramref name="mouse"/> in pixels (x right, y down), <paramref name="stick"/>
    /// inside the unit disc (x right, y up). Pushing either right looks right, up looks up.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Turn(Vector2 mouse, Vector2 stick, float deltaSeconds)
    {
        var parameters = Params;
        var right = mouse.X * parameters.MouseSpeed + stick.X * parameters.StickSpeed * deltaSeconds;
        var down = mouse.Y * parameters.MouseSpeed - stick.Y * parameters.StickSpeed * deltaSeconds;
        Yaw = MathF.IEEERemainder(Yaw - right * MathUtil.DegToRad, MathF.Tau);
        Pitch = ClampPitch(Pitch + down * MathUtil.DegToRad, parameters);
    }

    /// <summary>
    /// The camera for this frame: the point looked at eases toward <paramref name="target"/> (the player's position), the
    /// distance shrinks at once where <paramref name="solids"/> block the view and eases back out afterwards. With 0
    /// seconds nothing eases (paused).
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public CameraPose Follow(Vector3 target, float deltaSeconds, ISurfaceQuery? solids)
    {
        var parameters = Params;
        var wanted = target + new Vector3(0f, parameters.Height, 0f);
        // The limits may have changed under it (hot reload).
        Pitch = ClampPitch(Pitch, parameters);
        if (!_isPlaced)
        {
            _focus = wanted;
            _distance = Reach(_focus, Yaw, Pitch, parameters.Distance, parameters.WallGap, solids);
            _isPlaced = true;
            return Place(_focus, Yaw, Pitch, _distance);
        }
        _focus = new Vector3(Ease(_focus.X, wanted.X, parameters.Follow, deltaSeconds), Ease(_focus.Y, wanted.Y, parameters.FollowVertical, deltaSeconds), Ease(_focus.Z, wanted.Z, parameters.Follow, deltaSeconds));
        var reach = Reach(_focus, Yaw, Pitch, parameters.Distance, parameters.WallGap, solids);
        _distance = MathF.Min(Ease(_distance, reach, parameters.Return, deltaSeconds), reach);
        return Place(_focus, Yaw, Pitch, _distance);
    }

    /// <summary>The yaw that looks along <paramref name="forward"/> on the ground plane, so the camera is behind something heading that way; 0 for a vertical direction.</summary>
    public static float YawAlong(Vector3 forward)
    {
        var flat = forward with { Y = 0f };
        if (flat.LengthSquared() < 1e-8f)
            return 0f;
        return MathUtil.YawPitchFromForward(flat).Yaw;
    }

    /// <summary>The elevation inside the limits of <paramref name="parameters"/> (radians).</summary>
    public static float ClampPitch(float pitch, in OrbitCameraParams parameters) => Math.Clamp(pitch, parameters.PitchMin * MathUtil.DegToRad, parameters.PitchMax * MathUtil.DegToRad);

    /// <summary>The camera <paramref name="distance"/> away from <paramref name="focus"/>, raised by <paramref name="pitch"/> and looking at it along <paramref name="yaw"/>.</summary>
    public static CameraPose Place(Vector3 focus, float yaw, float pitch, float distance) => new(focus - MathUtil.ForwardFromYawPitch(yaw, -pitch) * distance, yaw, -pitch);

    /// <summary>
    /// How far from <paramref name="focus"/> the camera can be: <paramref name="distance"/>, or less where
    /// <paramref name="solids"/> are in the way, so that <paramref name="gap"/> stays between it and them. Never negative.
    /// </summary>
    public static float Reach(Vector3 focus, float yaw, float pitch, float distance, float gap, ISurfaceQuery? solids)
    {
        if (solids == null)
            return distance;
        // The ray is longer by the gap, so a wall just behind the camera pushes it in as well.
        var length = distance + gap;
        if (!solids.Raycast(focus, -MathUtil.ForwardFromYawPitch(yaw, -pitch) * length, out var hit))
            return distance;
        return Math.Clamp(hit.Fraction * length - gap, 0f, distance);
    }

    /// <summary>Exponential approach: after <paramref name="deltaSeconds"/> the gap to <paramref name="target"/> is e^-(rate·seconds) of what it was, whatever the frame rate.</summary>
    public static float Ease(float current, float target, float rate, float deltaSeconds) => target + (current - target) * MathF.Exp(-rate * deltaSeconds);
}
