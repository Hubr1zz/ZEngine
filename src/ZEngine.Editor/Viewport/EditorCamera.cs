using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Editor;

/// <summary>
/// The viewport's camera: fly with the right mouse button and WASD, wheel to step forward, F to look at the selection.
/// Also converts between the world and the pixels of the picture.
/// </summary>
public sealed class EditorCamera
{
    private const float FarPlane = 4000f;
    private const float FocusSeconds = 0.18f;
    private const float MinSpeed = 0.5f;
    private const float MaxSpeed = 64f;

    private readonly FlyCamera _fly;
    private Vector3 _from;
    private Vector3 _to;
    private float _moving = 1f;

    public EditorCamera(CameraPose pose)
    {
        _fly = new FlyCamera(pose);
        Update(Vector2.One, 60f);
    }

    public CameraPose Pose => _fly.Pose;

    public Vector3 Position => _fly.Position;

    public Vector3 Forward => _fly.Forward;

    /// <summary>Size of the picture in pixels.</summary>
    public Vector2 Size { get; private set; }

    public Matrix4x4 View { get; private set; }

    public Matrix4x4 Projection { get; private set; }

    public Matrix4x4 ViewProjection { get; private set; }

    /// <summary>Flying speed in m/s; the wheel changes it while the right button is held. 0 = from the parameters.</summary>
    public float Speed { get; set; }

    /// <summary>Takes over the size of the picture and the field of view; call once per frame after moving.</summary>
    public void Update(Vector2 size, float fovDegrees) => Update(size, fovDegrees, _fly.Pose);

    /// <summary>Like <see cref="Update(Vector2, float)"/> for a view that is not the editor's (the game's while it runs).</summary>
    public void Update(Vector2 size, float fovDegrees, CameraPose pose)
    {
        Size = Vector2.Max(size, Vector2.One);
        View = FlyCamera.View(pose);
        Projection = Matrix4x4.CreatePerspectiveFieldOfView(fovDegrees * MathUtil.DegToRad, Size.X / Size.Y, Renderer.NearPlane, FarPlane);
        ViewProjection = View * Projection;
    }

    /// <param name="input">This frame's movement; zero while the right button is up.</param>
    public void Fly(in CameraInput input, float deltaSeconds, float speed, float sensitivity)
    {
        if (_moving < 1f)
        {
            _moving = MathF.Min(_moving + deltaSeconds / FocusSeconds, 1f);
            var eased = 1f - (1f - _moving) * (1f - _moving);
            _fly.Position = Vector3.Lerp(_from, _to, eased);
        }
        if (input.Move != Vector3.Zero)
            _moving = 1f;
        _fly.Update(input, deltaSeconds, Speed > 0f ? Speed : speed, sensitivity);
    }

    public void ChangeSpeed(float notches, float standard) => Speed = Math.Clamp((Speed > 0f ? Speed : standard) * MathF.Pow(1.25f, notches), MinSpeed, MaxSpeed);

    /// <summary>Steps towards what is looked at.</summary>
    public void Dolly(float meters)
    {
        _moving = 1f;
        _fly.Position += _fly.Forward * meters;
    }

    /// <summary>Moves so that the box fills about half of the picture; the direction stays.</summary>
    public void Focus(Vector3 min, Vector3 max, float fovDegrees)
    {
        var radius = MathF.Max((max - min).Length() * 0.5f, 0.35f);
        var distance = radius / MathF.Sin(fovDegrees * MathUtil.DegToRad * 0.5f) * 1.25f;
        _from = _fly.Position;
        _to = (min + max) * 0.5f - _fly.Forward * distance;
        _moving = 0f;
    }

    public void Jump(CameraPose pose)
    {
        _moving = 1f;
        _fly.Position = pose.Position;
        _fly.Yaw = pose.Yaw;
        _fly.Pitch = pose.Pitch;
    }

    /// <summary>Ray through a pixel of the picture; the direction has length 1.</summary>
    public (Vector3 Origin, Vector3 Direction) RayAt(Vector2 pixel)
    {
        Matrix4x4.Invert(ViewProjection, out var inverse);
        var clip = new Vector2(pixel.X / Size.X * 2f - 1f, 1f - pixel.Y / Size.Y * 2f);
        var near = Vector4.Transform(new Vector4(clip, 0f, 1f), inverse);
        var far = Vector4.Transform(new Vector4(clip, 1f, 1f), inverse);
        var origin = new Vector3(near.X, near.Y, near.Z) / near.W;
        return (origin, Vector3.Normalize(new Vector3(far.X, far.Y, far.Z) / far.W - origin));
    }

    /// <summary>Pixel a point is drawn at; false when it is behind the camera.</summary>
    public bool TryProject(Vector3 world, out Vector2 pixel)
    {
        var clip = Vector4.Transform(new Vector4(world, 1f), ViewProjection);
        pixel = default;
        if (clip.W < Renderer.NearPlane)
            return false;
        pixel = ToPixel(clip);
        return true;
    }

    /// <summary>Pixels of a line, cut where it goes behind the camera; false when all of it is there.</summary>
    public bool TryProject(Vector3 from, Vector3 to, out Vector2 start, out Vector2 end)
    {
        var a = Vector4.Transform(new Vector4(from, 1f), ViewProjection);
        var b = Vector4.Transform(new Vector4(to, 1f), ViewProjection);
        start = default;
        end = default;
        const float near = Renderer.NearPlane;
        if (a.W < near && b.W < near)
            return false;
        if (a.W < near)
            a = Vector4.Lerp(a, b, (near - a.W) / (b.W - a.W));
        else if (b.W < near)
            b = Vector4.Lerp(b, a, (near - b.W) / (a.W - b.W));
        start = ToPixel(a);
        end = ToPixel(b);
        return true;
    }

    private Vector2 ToPixel(Vector4 clip) => new((clip.X / clip.W * 0.5f + 0.5f) * Size.X, (0.5f - clip.Y / clip.W * 0.5f) * Size.Y);
}
