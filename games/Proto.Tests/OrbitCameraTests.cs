using System.Numerics;
using ZEngine.Core;
using ZEngine.Runtime;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

/// <summary>The third-person camera's math (docs/第三人称相机.md): where it is, how far it turns, what blocks it, how it eases. No GPU.</summary>
public sealed class OrbitCameraTests
{
    private const float Tolerance = 1e-4f;
    private const float Frame = 1f / 60f;

    private static readonly OrbitCameraParams _defaults = new();

    /// <summary>Solids for the camera's ray: a floor at y = 0 seen from above, and a wall across the ray at a fraction of its length.</summary>
    private sealed class Solids : ISurfaceQuery
    {
        public bool HasFloor { get; set; }

        /// <summary>Fraction of the ray at which a wall stands; negative for none.</summary>
        public float Wall { get; set; } = -1f;

        public int Rays { get; private set; }

        public bool Raycast(Vector3 origin, Vector3 delta, out SurfaceHit hit)
        {
            Rays++;
            hit = default;
            var fraction = Wall;
            if (HasFloor && delta.Y < 0f && origin.Y > 0f && -origin.Y / delta.Y <= 1f)
                fraction = -origin.Y / delta.Y;
            if (fraction < 0f)
                return false;
            hit = new SurfaceHit(origin + delta * fraction, Vector3.UnitY, fraction);
            return true;
        }

        public bool SphereContact(Vector3 center, float radius, out Vector3 normal, out float depth)
        {
            normal = default;
            depth = 0f;
            return false;
        }
    }

    private static void AssertNear(Vector3 expected, Vector3 actual) => Assert.True(Vector3.Distance(expected, actual) < Tolerance, $"expected {expected}, got {actual}");

    [Fact]
    public void TheCameraIsBehindAndAboveThePointAndLooksAtIt()
    {
        var focus = new Vector3(3f, 1f, -2f);
        // Yaw 0 looks down -Z, so the camera is on the +Z side.
        AssertNear(focus + new Vector3(0f, 0f, 2.5f), OrbitCamera.Place(focus, 0f, 0f, 2.5f).Position);
        for (var yaw = -3f; yaw <= 3f; yaw += 0.7f)
        {
            for (var pitch = -0.2f; pitch <= 1f; pitch += 0.3f)
            {
                var pose = OrbitCamera.Place(focus, yaw, pitch, 2.5f);
                Assert.Equal(2.5f, Vector3.Distance(pose.Position, focus), 4);
                Assert.Equal(focus.Y + 2.5f * MathF.Sin(pitch), pose.Position.Y, 4);
                AssertNear(focus, pose.Position + MathUtil.ForwardFromYawPitch(pose.Yaw, pose.Pitch) * 2.5f);
                Assert.Equal(yaw, pose.Yaw);
            }
        }
    }

    [Fact]
    public void ItStartsBehindTheCreatureAtTheStartingElevation()
    {
        var camera = new OrbitCamera();
        var heading = new Vector3(1f, 0.4f, 0f);
        camera.Reset(OrbitCamera.YawAlong(heading));
        var pose = camera.Follow(Vector3.Zero, Frame, null);
        var focus = new Vector3(0f, _defaults.Height, 0f);
        Assert.Equal(_defaults.Distance, Vector3.Distance(pose.Position, focus), 4);
        Assert.Equal(_defaults.PitchStart * MathUtil.DegToRad, camera.Pitch, 5);
        // Behind: on the side the creature comes from, level with its heading on the ground.
        var back = pose.Position - focus;
        Assert.True(back.X < 0f);
        Assert.Equal(0f, back.Z, 4);
        Assert.Equal(0f, OrbitCamera.YawAlong(Vector3.UnitY));
    }

    [Fact]
    public void TurningIsLimitedInPitchAndFreeInYaw()
    {
        var camera = new OrbitCamera();
        camera.Reset(0f);
        camera.Turn(new Vector2(0f, 100000f), Vector2.Zero, Frame);
        Assert.Equal(_defaults.PitchMax * MathUtil.DegToRad, camera.Pitch, 5);
        camera.Turn(new Vector2(0f, -100000f), Vector2.Zero, Frame);
        Assert.Equal(_defaults.PitchMin * MathUtil.DegToRad, camera.Pitch, 5);
        // The stick has the same limits.
        for (var i = 0; i < 600; i++)
            camera.Turn(Vector2.Zero, -Vector2.UnitY, Frame);
        Assert.Equal(_defaults.PitchMax * MathUtil.DegToRad, camera.Pitch, 5);
        for (var i = 0; i < 6000; i++)
            camera.Turn(Vector2.Zero, Vector2.UnitX, Frame);
        Assert.InRange(camera.Yaw, -MathF.PI, MathF.PI);
    }

    [Fact]
    public void MouseAndStickTurnTheSameWayAsTheFreeCamera()
    {
        var camera = new OrbitCamera();
        camera.Reset(0f);
        var pitch = camera.Pitch;
        // Dragging right looks right (yaw falls); dragging down looks down, which lifts the camera.
        camera.Turn(new Vector2(10f, 5f), Vector2.Zero, Frame);
        Assert.Equal(-10f * _defaults.MouseSpeed * MathUtil.DegToRad, camera.Yaw, 5);
        Assert.Equal(pitch + 5f * _defaults.MouseSpeed * MathUtil.DegToRad, camera.Pitch, 5);
        camera.Reset(0f);
        // A second of full stick to the right and up.
        for (var i = 0; i < 60; i++)
            camera.Turn(Vector2.Zero, new Vector2(1f, 0.1f), Frame);
        Assert.Equal(-_defaults.StickSpeed * MathUtil.DegToRad, camera.Yaw, 3);
        Assert.Equal(pitch - 0.1f * _defaults.StickSpeed * MathUtil.DegToRad, camera.Pitch, 3);
        // Nothing turns without input or without time on the stick.
        var yaw = camera.Yaw;
        camera.Turn(Vector2.Zero, Vector2.Zero, Frame);
        camera.Turn(Vector2.Zero, Vector2.One, 0f);
        Assert.Equal(yaw, camera.Yaw);
    }

    /// <summary>The player walks straight ahead and turns; the camera keeps its direction (no spinning, no recentering) and stays with it.</summary>
    [Fact]
    public void WalkingDoesNotTurnTheCamera()
    {
        var camera = new OrbitCamera();
        camera.Reset(0.6f);
        var position = Vector3.Zero;
        var pose = camera.Follow(position, Frame, null);
        for (var i = 0; i < 300; i++)
        {
            var heading = i < 150 ? MathUtil.ForwardFromYawPitch(0.6f, 0f) : Vector3.UnitX;
            position += heading * 1.5f * Frame;
            pose = camera.Follow(position, Frame, null);
            Assert.Equal(0.6f, pose.Yaw);
            Assert.Equal(-_defaults.PitchStart * MathUtil.DegToRad, pose.Pitch, 5);
        }
        // It trails by less than a step of the creature.
        var focus = pose.Position + MathUtil.ForwardFromYawPitch(pose.Yaw, pose.Pitch) * _defaults.Distance;
        Assert.InRange(Vector3.Distance(focus, position + new Vector3(0f, _defaults.Height, 0f)), 0.01f, 0.3f);
    }

    [Fact]
    public void ThePointLookedAtEasesAndTheHeightEasesMoreSlowly()
    {
        var camera = new OrbitCamera();
        camera.Reset(0f);
        var start = camera.Follow(Vector3.Zero, Frame, null).Position;
        // Paused: nothing moves.
        AssertNear(start, camera.Follow(new Vector3(1f, 1f, 0f), 0f, null).Position);
        var moved = camera.Follow(new Vector3(1f, 1f, 0f), 0.1f, null).Position - start;
        Assert.Equal(1f - MathF.Exp(-_defaults.Follow * 0.1f), moved.X, 4);
        Assert.Equal(1f - MathF.Exp(-_defaults.FollowVertical * 0.1f), moved.Y, 4);
        Assert.True(moved.Y < moved.X);
        for (var i = 0; i < 600; i++)
            moved = camera.Follow(new Vector3(1f, 1f, 0f), Frame, null).Position - start;
        AssertNear(new Vector3(1f, 1f, 0f), moved);
        // Another player is followed from where it is.
        camera.Jump();
        AssertNear(start + new Vector3(50f, 0f, 0f), camera.Follow(new Vector3(50f, 0f, 0f), Frame, null).Position);
    }

    [Fact]
    public void EasingDoesNotDependOnTheFrameRate()
    {
        var once = OrbitCamera.Ease(0f, 1f, 7f, 0.1f);
        var twice = OrbitCamera.Ease(OrbitCamera.Ease(0f, 1f, 7f, 0.04f), 1f, 7f, 0.06f);
        Assert.Equal(once, twice, 5);
        Assert.Equal(3f, OrbitCamera.Ease(3f, 9f, 7f, 0f));
        Assert.Equal(9f, OrbitCamera.Ease(3f, 9f, 7f, 100f), 5);
    }

    [Fact]
    public void SolidsInTheWayShortenTheDistance()
    {
        var solids = new Solids();
        Assert.Equal(2.5f, OrbitCamera.Reach(Vector3.Zero, 0f, 0f, 2.5f, 0.2f, null));
        Assert.Equal(2.5f, OrbitCamera.Reach(Vector3.Zero, 0f, 0f, 2.5f, 0.2f, solids));
        // The ray reaches the gap further than the camera.
        solids.Wall = 0.5f;
        Assert.Equal(0.5f * 2.7f - 0.2f, OrbitCamera.Reach(Vector3.Zero, 0f, 0f, 2.5f, 0.2f, solids), 5);
        // A wall right behind the camera still pushes it in; one against the player leaves no negative distance.
        solids.Wall = 0.99f;
        Assert.InRange(OrbitCamera.Reach(Vector3.Zero, 0f, 0f, 2.5f, 0.2f, solids), 2.4f, 2.5f);
        solids.Wall = 0.01f;
        Assert.Equal(0f, OrbitCamera.Reach(Vector3.Zero, 0f, 0f, 2.5f, 0.2f, solids));
    }

    [Fact]
    public void TheCameraStaysAboveTheFloor()
    {
        var solids = new Solids { HasFloor = true };
        var camera = new OrbitCamera();
        camera.Reset(0f);
        // Looking up from below: without the floor the camera would be under it.
        camera.Turn(new Vector2(0f, -100000f), Vector2.Zero, Frame);
        var target = new Vector3(0f, 0.05f, 0f);
        Assert.True(camera.Follow(target, Frame, null).Position.Y < 0f);
        camera.Jump();
        var pose = camera.Follow(target, Frame, solids);
        Assert.True(pose.Position.Y > 0f, $"camera at {pose.Position}");
        // The gap is along the ray, so the camera is closer to the player than the floor's crossing.
        Assert.True(Vector3.Distance(pose.Position, target + new Vector3(0f, _defaults.Height, 0f)) < _defaults.Distance);
    }

    [Fact]
    public void ItMovesInAtOnceAndBackOutGradually()
    {
        var solids = new Solids();
        var camera = new OrbitCamera();
        camera.Reset(0f);
        var focus = new Vector3(0f, _defaults.Height, 0f);
        float Distance(float seconds) => Vector3.Distance(camera.Follow(Vector3.Zero, seconds, solids).Position, focus);
        Assert.Equal(_defaults.Distance, Distance(Frame), 4);
        solids.Wall = 0.5f;
        var blocked = 0.5f * (_defaults.Distance + _defaults.WallGap) - _defaults.WallGap;
        Assert.Equal(blocked, Distance(Frame), 4);
        solids.Wall = -1f;
        var previous = blocked;
        for (var i = 0; i < 20; i++)
        {
            var distance = Distance(Frame);
            Assert.True(distance > previous && distance < _defaults.Distance, $"frame {i}: {previous} -> {distance}");
            previous = distance;
        }
        // Paused: it stays where it is.
        Assert.Equal(previous, Distance(0f), 5);
        for (var i = 0; i < 600; i++)
            previous = Distance(Frame);
        Assert.Equal(_defaults.Distance, previous, 3);
        // One ray a frame.
        var rays = solids.Rays;
        Distance(Frame);
        Assert.Equal(rays + 1, solids.Rays);
    }

    [Fact]
    public void NewLimitsApplyToTheCameraAsItIs()
    {
        var camera = new OrbitCamera();
        camera.Reset(0f);
        camera.Turn(new Vector2(0f, 100000f), Vector2.Zero, Frame);
        camera.Params = Read("camera.pitch_max = 30\ncamera.distance = 1\n");
        var pose = camera.Follow(Vector3.Zero, Frame, null);
        Assert.Equal(-30f * MathUtil.DegToRad, pose.Pitch, 5);
        Assert.Equal(1f, Vector3.Distance(pose.Position, new Vector3(0f, _defaults.Height, 0f)), 4);
    }

    private static OrbitCameraParams Read(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        return OrbitCameraParams.Read(file, "camera.params");
    }

    [Fact]
    public void ParametersComeFromTheFileAndElseFromTheDefaults()
    {
        Assert.Equal(_defaults, Read("# nothing\n"));
        Assert.Equal(2.5f, _defaults.Distance);
        Assert.Equal(0.3f, _defaults.Height);
        Assert.Equal((20f, -10f, 60f), (_defaults.PitchStart, _defaults.PitchMin, _defaults.PitchMax));
        var read = Read("camera.distance = 4\ncamera.height = 1.5\ncamera.pitch_start = 10\ncamera.pitch_min = 0\ncamera.pitch_max = 45\ncamera.mouse_speed = 0.3\ncamera.stick_speed = 90\ncamera.follow = 20\ncamera.follow_vertical = 2\ncamera.wall_gap = 0.1\ncamera.return = 3\n");
        Assert.Equal(new OrbitCameraParams { Distance = 4f, Height = 1.5f, PitchStart = 10f, PitchMin = 0f, PitchMax = 45f, MouseSpeed = 0.3f, StickSpeed = 90f, Follow = 20f, FollowVertical = 2f, WallGap = 0.1f, Return = 3f }, read);
        Assert.Equal(_defaults with { Distance = 4f }, Read("camera.distance = 4\n"));
    }

    [Theory]
    [InlineData("camera.distance = 2\ncamera.distence = 3\n", "camera.params:2: 'camera.distence'")]
    [InlineData("camera.distance = far\n", "camera.params:1: 'camera.distance' must be a number")]
    [InlineData("camera.distance = 0\n", "must be between 0.1 and 100, got 0")]
    [InlineData("camera.pitch_max = 120\n", "must be between -89 and 89")]
    [InlineData("camera.pitch_min = 30\ncamera.pitch_max = 10\ncamera.pitch_start = 20\n", "camera.pitch_min (30) is above camera.pitch_max (10)")]
    [InlineData("camera.pitch_max = 10\n", "camera.pitch_start (20) is outside")]
    public void BrokenParametersAreRefusedByName(string text, string expected)
    {
        var error = Assert.Throws<FormatException>(() => Read(text));
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    /// <summary>The files the games ship list every key, commented out: they read as the defaults, and uncommenting any line is valid.</summary>
    [Theory]
    [InlineData("games/Proto/assets/camera.params")]
    [InlineData("games/Empty/assets/camera.params")]
    public void TheGamesFilesAreTheDefaults(string path)
    {
        Assert.Equal(_defaults, OrbitCameraParams.Read(CreatureScenes.Load(path), path));
        var lines = File.ReadAllLines(Path.Combine(CreatureScenes.Root, path));
        var uncommented = string.Join('\n', lines.Select(line => line.StartsWith("# camera.", StringComparison.Ordinal) ? line[2..] : line));
        Assert.True(ParamFile.TryParse(uncommented, out var file, out var error), error);
        Assert.Equal(11, file.Keys.Count);
        Assert.Equal(_defaults, OrbitCameraParams.Read(file, path));
    }
}
