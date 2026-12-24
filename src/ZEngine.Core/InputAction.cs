using System.Collections.Immutable;

namespace ZEngine.Core;

public enum InputKind
{
    /// <summary>Digital: 0 released, 1 pressed.</summary>
    Button,

    /// <summary>One analog value in [-1, 1]; quantized to a 16-bit integer before it reaches the simulation.</summary>
    Axis,

    /// <summary>Two analog values inside the unit disc (a stick); each component is quantized like <see cref="Axis"/>.</summary>
    Axis2D,
}

/// <summary>
/// An abstract input action. <paramref name="Id"/> is a readable name with a module prefix (D17), e.g. <c>player.jump</c>,
/// declared with <see cref="IdAttribute"/> on the constant that holds it.
/// Replays store these ids, not physical controls, so rebinding does not invalidate old replays.
/// </summary>
public readonly record struct InputAction(string Id, InputKind Kind);

/// <summary>
/// Menu actions (D29). The host and the in-game UI read them; they never reach the simulation or a replay. Every input map
/// may bind them next to the game's own actions; a game must not declare actions of module <see cref="Module"/>.
/// </summary>
public static class UiActions
{
    public const string Module = "ui";

    [Id("ui.up")] public const string Up = "ui.up";
    [Id("ui.down")] public const string Down = "ui.down";
    [Id("ui.left")] public const string Left = "ui.left";
    [Id("ui.right")] public const string Right = "ui.right";
    [Id("ui.confirm")] public const string Confirm = "ui.confirm";
    [Id("ui.back")] public const string Back = "ui.back";

    /// <summary>Opens (and closes) the menu; the only menu action that also works during gameplay.</summary>
    [Id("ui.menu")] public const string Menu = "ui.menu";

    public static ImmutableArray<InputAction> All { get; } = [new(Up, InputKind.Button), new(Down, InputKind.Button), new(Left, InputKind.Button), new(Right, InputKind.Button), new(Confirm, InputKind.Button), new(Back, InputKind.Button), new(Menu, InputKind.Button)];
}
