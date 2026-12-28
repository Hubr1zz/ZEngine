using System.Collections.Immutable;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Games.Empty;

/// <summary>The creature the player steers. At most one per scene.</summary>
[Component("player", Hint = "玩家：这只生物由键盘和手柄操控")]
public record struct PlayerComponent()
{
    [Field("pace", Min = 0.1, Max = 1, Hint = "推满摇杆时走多快，1 是它能走的最快速度")]
    public float Pace = 1f;
}

/// <summary>A creature that walks about by itself: to a random place around where it started, a rest, and on.</summary>
[Component("wander", Hint = "漫步：这只生物自己在出生点附近走动")]
public record struct WanderComponent()
{
    [Field("radius", Unit = "m", Min = 0.5, Max = 100, Hint = "离出生点最远走多远")]
    public float Radius = 3f;

    [Field("pause", Unit = "s", Min = 0, Max = 60, Hint = "走到以后歇多久")]
    public float Pause = 1f;

    [Field("pace", Min = 0.1, Max = 1, Hint = "走多快，1 是它能走的最快速度")]
    public float Pace = 0.6f;
}

/// <summary>What the simulation and replays get: movement along the axes of the world.</summary>
public static class EmptyActions
{
    [Id("empty.move_x")] public const string MoveX = "empty.move_x";
    [Id("empty.move_z")] public const string MoveZ = "empty.move_z";

    /// <summary>The movement, and the developer's override of the rain for scenes with weather (the 天气 panel; a published game never sets it).</summary>
    public static InputLayout Layout { get; } = new([new(MoveX, InputKind.Axis), new(MoveZ, InputKind.Axis), new(WeatherActions.Rain, InputKind.Axis)]);
}

/// <summary>What the player's devices drive, bound in <c>games/Empty/assets/input.params</c>: one stick to move, relative to the camera, and one to turn the camera.</summary>
public static class EmptyControls
{
    [Id("empty.move")] public const string Move = "empty.move";

    /// <summary>Turns the third-person camera (<see cref="IGame.LookControl"/>); the simulation never sees it.</summary>
    [Id("empty.look")] public const string Look = "empty.look";

    public static ImmutableArray<InputAction> All { get; } = [new(Move, InputKind.Axis2D), new(Look, InputKind.Axis2D)];
}

/// <summary>What tools may ask the game's brain about a running world without being able to change it.</summary>
public interface IWanderers
{
    /// <summary>The creature walks about by itself (<see cref="WanderComponent"/>).</summary>
    bool IsWanderer(Handle creature);
}
