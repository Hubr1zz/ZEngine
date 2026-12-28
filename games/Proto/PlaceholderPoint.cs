using System.Collections.Immutable;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto;

// TEST PLACEHOLDER (S2): minimal gameplay so determinism, replay and state export have something to exercise.
// Replace with real game modules; nothing outside tests should depend on its behavior or constants.

/// <summary>
/// TEST PLACEHOLDER: input actions of the prototype game. Each id is declared with <see cref="IdAttribute"/> (D17); the
/// constant repeats it so it can be used as a value, and ZEngine.Analyzers keeps the two equal (ZE0014).
/// </summary>
public static class PlaceholderActions
{
    [Id("player.move_x")] public const string MoveX = "player.move_x";
    [Id("player.move_z")] public const string MoveZ = "player.move_z";
    [Id("player.jump")] public const string Jump = "player.jump";

    public static InputLayout Layout { get; } = new([new(MoveX, InputKind.Axis), new(MoveZ, InputKind.Axis), new(Jump, InputKind.Button)]);
}

/// <summary>
/// What the player's devices drive, bound in <c>games/Proto/assets/input.params</c>. Movement is one camera-relative stick
/// here; the simulation and replays get it as the world axes <see cref="PlaceholderActions.MoveX"/> and
/// <see cref="PlaceholderActions.MoveZ"/>, so replays do not depend on the camera.
/// </summary>
public static class PlayerControls
{
    [Id("player.move")] public const string Move = "player.move";

    /// <summary>Turns the third-person camera (<see cref="IGame.LookControl"/>); the simulation never sees it.</summary>
    [Id("player.look")] public const string Look = "player.look";

    public static ImmutableArray<InputAction> All { get; } = [new(Move, InputKind.Axis2D), new(PlaceholderActions.Jump, InputKind.Button), new(Look, InputKind.Axis2D)];
}

/// <summary>
/// TEST PLACEHOLDER: world module <see cref="ModuleId"/>, a point on the ground plane (Y up), pushed by the move axes with
/// seeded random jitter, jumping while the jump button is held and it is on the ground. In a streamed world
/// (<see cref="WorldStream"/>) the solids of the active cells push it out like a ball standing on the point, so walls stop
/// it. State keys <c>placeholder.*</c>.
/// </summary>
[State]
public sealed partial class PlaceholderPoint : IWorldModule
{
    [Id("placeholder.point")] public const string ModuleId = "placeholder.point";

    private const float Acceleration = 20f;
    private const float JitterAcceleration = 2f;
    private const float Damping = 4f;
    private const float JumpSpeed = 5f;
    private const float Gravity = 9.81f;
    private const float Radius = 0.25f;

    [StateField("placeholder.position")] private Vector3 _position;
    [StateField("placeholder.velocity")] private Vector3 _velocity;

    public string Id => ModuleId;

    public Vector3 Position => _position;

    public Vector3 Velocity => _velocity;

    [StateField("placeholder.jumps")]
    public int Jumps { get; private set; }

    public void Step(World world, InputFrame input)
    {
        var dt = world.TickSeconds;
        var moveX = InputFrame.AxisToFloat(input.GetAxis(PlaceholderActions.MoveX));
        var moveZ = InputFrame.AxisToFloat(input.GetAxis(PlaceholderActions.MoveZ));
        var jitterX = (world.NextFloat() - 0.5f) * JitterAcceleration;
        var jitterZ = (world.NextFloat() - 0.5f) * JitterAcceleration;
        _velocity.X += (moveX * Acceleration + jitterX - _velocity.X * Damping) * dt;
        _velocity.Z += (moveZ * Acceleration + jitterZ - _velocity.Z * Damping) * dt;
        if (_position.Y <= 0f && input.GetButton(PlaceholderActions.Jump))
        {
            _velocity.Y = JumpSpeed;
            Jumps++;
        }
        _velocity.Y -= Gravity * dt;
        _position += _velocity * dt;
        if (world.Get<WorldStream>() is { } solids)
            PushOut(solids);
        if (_position.Y >= 0f)
            return;
        _position.Y = 0f;
        _velocity.Y = 0f;
    }

    private void PushOut(WorldStream solids)
    {
        if (!solids.Pushout(_position + new Vector3(0f, Radius, 0f), Radius, Vector3.UnitY, Radius, out var normal, out var depth))
            return;
        _position += normal * depth;
        _velocity -= normal * MathF.Min(Vector3.Dot(_velocity, normal), 0f);
    }

    public void Write(ParamWriter writer) => WriteState(writer, "");

    public static PlaceholderPoint Read(ParamReader reader) => ReadState(reader, "");
}
