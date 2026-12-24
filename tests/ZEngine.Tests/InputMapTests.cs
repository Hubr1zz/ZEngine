using System.Collections.Immutable;
using System.Numerics;
using SDL;
using ZEngine.Core;
using ZEngine.Platform;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>Input map text, dead zones and contexts, on an injected physical state (no window, no device).</summary>
public sealed class InputMapTests
{
    private const string Move = "test.move";
    private const string Throttle = "test.throttle";
    private const string Jump = "test.jump";
    private const double Frame = 1.0 / 60.0;

    private const string Map = """
        key.up.test.move = up w
        key.down.test.move = down
        key.left.test.move = left
        key.right.test.move = right
        pad.test.move = left_stick dpad
        pad.deadzone.test.move = 0.2
        key.positive.test.throttle = e
        key.negative.test.throttle = q
        pad.test.throttle = right_trigger
        pad.deadzone.test.throttle = 0.1
        key.test.jump = space left_shift
        mouse.test.jump = left wheel_up
        pad.test.jump = south left_trigger
        pad.deadzone.test.jump = 0.5
        key.ui.confirm = space
        key.ui.menu = escape
        """;

    private static readonly ImmutableArray<InputAction> _actions = [new(Move, InputKind.Axis2D), new(Throttle, InputKind.Axis), new(Jump, InputKind.Button)];

    private readonly Input _input = new() { Gamepad = new GamepadState() };

    private static InputMap Parse(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        return InputMap.Parse("test.params", file, _actions);
    }

    private void Hold(SDL_Scancode key, bool down = true) => _input.SetDown(key, down);

    private void Stick(float x, float up)
    {
        _input.Gamepad.SetAxis(SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFTX, x);
        _input.Gamepad.SetAxis(SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFTY, -up);
    }

    private ActionInput Sampled(ActionInput? actions = null)
    {
        actions ??= new ActionInput(Parse(Map));
        actions.Update(_input, Frame);
        return actions;
    }

    [Fact]
    public void KeysFormA2DAxisInsideTheUnitDisc()
    {
        Hold(SDL_Scancode.SDL_SCANCODE_UP);
        Assert.Equal(Vector2.UnitY, Sampled().Axis2D(Move));
        Hold(SDL_Scancode.SDL_SCANCODE_RIGHT);
        var diagonal = Sampled().Axis2D(Move);
        Assert.Equal(1f, diagonal.Length(), 5);
        Assert.Equal(diagonal.X, diagonal.Y);
        Hold(SDL_Scancode.SDL_SCANCODE_LEFT);
        Hold(SDL_Scancode.SDL_SCANCODE_W); // a second key of the same direction adds nothing beyond full deflection
        Assert.Equal(Vector2.UnitY, Sampled().Axis2D(Move));
        Hold(SDL_Scancode.SDL_SCANCODE_W, false);
        Hold(SDL_Scancode.SDL_SCANCODE_DOWN);
        Assert.Equal(Vector2.Zero, Sampled().Axis2D(Move));
    }

    [Fact]
    public void TheDeadZoneIsRadialAndRisesFromZero()
    {
        Stick(0.15f, 0.1f);
        Assert.Equal(Vector2.Zero, Sampled().Axis2D(Move));
        Stick(0f, 0.2f);
        Assert.Equal(Vector2.Zero, Sampled().Axis2D(Move));
        Stick(0f, 0.6f);
        Assert.Equal(0.5f, Sampled().Axis2D(Move).Y, 5);
        Stick(0.15f, 0.9f); // a small x survives next to a large y: the zone is a disc, not a cross
        Assert.True(Sampled().Axis2D(Move).X > 0.1f);
        Stick(1f, 1f); // a square gate does not go faster diagonally
        Assert.Equal(1f, Sampled().Axis2D(Move).Length(), 5);
        Stick(-1f, 0f);
        Assert.Equal<short>(-32767, InputFrame.QuantizeAxis(Sampled().Axis2D(Move).X));
    }

    [Fact]
    public void OneDimensionalAxesAndPressedTriggers()
    {
        Hold(SDL_Scancode.SDL_SCANCODE_Q);
        Assert.Equal(-1f, Sampled().Axis(Throttle));
        Hold(SDL_Scancode.SDL_SCANCODE_Q, false);
        _input.Gamepad.SetAxis(SDL_GamepadAxis.SDL_GAMEPAD_AXIS_RIGHT_TRIGGER, 0.55f);
        Assert.Equal(0.5f, Sampled().Axis(Throttle), 5);

        _input.Gamepad.SetAxis(SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFT_TRIGGER, 0.5f);
        Assert.False(Sampled().IsDown(Jump));
        _input.Gamepad.SetAxis(SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFT_TRIGGER, 0.51f);
        Assert.True(Sampled().IsDown(Jump));
    }

    [Fact]
    public void AnyOfSeveralControlsPressesAButton()
    {
        Assert.False(Sampled().IsDown(Jump));
        Hold(SDL_Scancode.SDL_SCANCODE_LSHIFT);
        Assert.True(Sampled().IsDown(Jump));
        Hold(SDL_Scancode.SDL_SCANCODE_LSHIFT, false);
        _input.SetMouseButton(1, true);
        Assert.True(Sampled().IsDown(Jump));
        _input.SetMouseButton(1, false);
        _input.BeginFrame();
        Assert.False(Sampled().IsDown(Jump));
        _input.MouseWheel = 1f;
        Assert.True(Sampled().IsDown(Jump));
        _input.MouseWheel = -1f;
        Assert.False(Sampled().IsDown(Jump));
        _input.Gamepad.SetButton(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_SOUTH, true);
        Assert.True(Sampled().IsDown(Jump));
    }

    [Fact]
    public void SensitivityAndInversionArePerDevice()
    {
        var actions = new ActionInput(Parse("""
            mouse.test.move = move
            mouse.sensitivity.test.move = 0.5
            mouse.invert.test.move = y
            pad.test.move = right_stick
            pad.deadzone.test.move = 0
            pad.sensitivity.test.move = 2
            pad.invert.test.move = xy
            """));
        _input.MouseMotion = new Vector2(10f, 0f); // 10 pixels in 1/60 s = 600 pixels/s = 0.6
        Assert.Equal(0.3f, Sampled(actions).Axis2D(Move).X, 4);
        _input.MouseMotion = new Vector2(0f, 10f); // the mouse moved down, inverted: up
        Assert.Equal(0.3f, Sampled(actions).Axis2D(Move).Y, 4);
        _input.MouseMotion = Vector2.Zero;
        _input.Gamepad.SetAxis(SDL_GamepadAxis.SDL_GAMEPAD_AXIS_RIGHTX, 0.25f);
        Assert.Equal(-0.5f, Sampled(actions).Axis2D(Move).X, 4);
        _input.Gamepad.SetAxis(SDL_GamepadAxis.SDL_GAMEPAD_AXIS_RIGHTX, 1f);
        Assert.Equal(-1f, Sampled(actions).Axis2D(Move).X);
    }

    [Theory]
    [InlineData("key.test.jump = spce", 1, "unknown key control 'spce'")]
    [InlineData("# comment\n\npad.test.jump = a", 3, "unknown pad control 'a'")]
    [InlineData("key.test.jmp = space", 1, "names no known action")]
    [InlineData("gamepad.test.jump = south", 1, "unknown key 'gamepad.test.jump'")]
    [InlineData("key.test.move = up", 1, "cannot drive")]
    [InlineData("pad.test.throttle = left_stick", 1, "cannot drive")]
    [InlineData("pad.up.test.move = left_stick_y", 1, "cannot drive")]
    [InlineData("key.up.test.throttle = w", 1, "is a direction of a Axis2D")]
    [InlineData("key.test.jump = space\npad.test.move = left_stick", 2, "'pad.deadzone.test.move' must be set")]
    [InlineData("pad.up.test.move = left_stick_up", 1, "'pad.deadzone.test.move' must be set")]
    [InlineData("pad.deadzone.test.move = 1", 1, "below 1")]
    [InlineData("pad.deadzone.test.move = much", 1, "must be a number")]
    [InlineData("pad.sensitivity.test.move = -1", 1, "above 0")]
    [InlineData("pad.sensitivity.test.jump = 1", 1, "not a direction or setting")]
    [InlineData("pad.invert.test.throttle = y", 1, "must be x")]
    [InlineData("key.deadzone.test.move = 0.1", 1, "not a direction or setting")]
    public void ErrorsNameFileAndLine(string text, int line, string message)
    {
        var error = Assert.Throws<FormatException>(() => Parse(text)).Message;
        Assert.StartsWith($"test.params:{line}: ", error);
        Assert.Contains(message, error);
    }

    [Fact]
    public void UnboundActionsAreListedAndReservedOnesRejected()
    {
        var unbound = Parse("key.test.jump = space").UnboundActions.ToList();
        Assert.Contains(Move, unbound);
        Assert.Contains(UiActions.Confirm, unbound);
        Assert.DoesNotContain(Jump, unbound);
        Assert.Throws<ArgumentException>(() => InputMap.Empty([new InputAction("ui.extra", InputKind.Button)]));
        var actions = new ActionInput(InputMap.Empty(_actions));
        Assert.Throws<ArgumentException>(() => actions.Axis(Move));
        Assert.Throws<ArgumentException>(() => actions.IsDown("test.unknown"));
        Assert.Throws<ArgumentException>(() => actions.Map = InputMap.Empty([]));
    }

    [Fact]
    public void AnOpenMenuNeutralizesTheGameActionsAtOnce()
    {
        Hold(SDL_Scancode.SDL_SCANCODE_SPACE);
        Hold(SDL_Scancode.SDL_SCANCODE_UP);
        var actions = Sampled();
        Assert.True(actions.IsDownOrTapped(Jump));
        Assert.False(actions.IsDown(UiActions.Confirm)); // menu actions are closed during gameplay

        actions.Context = InputContext.Menu;
        Assert.False(actions.IsDownOrTapped(Jump));
        Assert.Equal(Vector2.Zero, actions.Axis2D(Move));
        Sampled(actions);
        Assert.False(actions.IsDownOrTapped(Jump));
        Assert.Equal(Vector2.Zero, actions.Axis2D(Move));
        Assert.False(actions.WasPressed(UiActions.Confirm)); // the held jump key does not confirm

        Hold(SDL_Scancode.SDL_SCANCODE_SPACE, false);
        Sampled(actions);
        Hold(SDL_Scancode.SDL_SCANCODE_SPACE);
        Assert.True(Sampled(actions).WasPressed(UiActions.Confirm));
        Assert.False(Sampled(actions).WasPressed(UiActions.Confirm)); // only on the frame it goes down
    }

    [Fact]
    public void AButtonHeldWhileTheMenuClosesWaitsForItsRelease()
    {
        var actions = new ActionInput(Parse(Map)) { Context = InputContext.Menu };
        Hold(SDL_Scancode.SDL_SCANCODE_SPACE);
        Hold(SDL_Scancode.SDL_SCANCODE_UP);
        Assert.True(Sampled(actions).WasPressed(UiActions.Confirm));
        actions.Context = InputContext.Gameplay;
        Sampled(actions);
        Assert.False(actions.IsDownOrTapped(Jump));
        Assert.Equal(Vector2.UnitY, actions.Axis2D(Move)); // movement resumes without letting go
        Hold(SDL_Scancode.SDL_SCANCODE_SPACE, false);
        Assert.False(Sampled(actions).IsDownOrTapped(Jump));
        Hold(SDL_Scancode.SDL_SCANCODE_SPACE);
        Assert.True(Sampled(actions).IsDownOrTapped(Jump));
    }

    [Fact]
    public void TheMenuButtonWorksInBothContexts()
    {
        Hold(SDL_Scancode.SDL_SCANCODE_ESCAPE);
        var actions = Sampled();
        Assert.True(actions.WasPressed(UiActions.Menu));
        actions.Context = InputContext.Menu;
        Assert.False(Sampled(actions).WasPressed(UiActions.Menu));
        Hold(SDL_Scancode.SDL_SCANCODE_ESCAPE, false);
        Sampled(actions);
        Hold(SDL_Scancode.SDL_SCANCODE_ESCAPE);
        Assert.True(Sampled(actions).WasPressed(UiActions.Menu));
    }

    [Fact]
    public void ATapIsKeptUntilATickSawIt()
    {
        _input.SetPressed(SDL_Scancode.SDL_SCANCODE_SPACE); // pressed and released within one frame
        var actions = Sampled();
        _input.BeginFrame();
        Sampled(actions); // a frame without a tick
        Assert.False(actions.IsDown(Jump));
        Assert.True(actions.IsDownOrTapped(Jump));
        actions.ClearTaps();
        Assert.False(actions.IsDownOrTapped(Jump));
    }

    [Fact]
    public void SamplingDoesNotAllocate()
    {
        var actions = Sampled();
        Stick(0.5f, 0.5f);
        Sampled(actions);
        var perFrame = ManagedAllocation.PerFrame(100, _ =>
        {
            actions.Update(_input, Frame);
            actions.Axis2D(Move);
            actions.IsDownOrTapped(Jump);
        });
        Assert.Equal(0.0, perFrame);
    }
}
