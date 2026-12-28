using System.Collections.Immutable;
using System.Numerics;
using SDL;
using ZEngine.Core;
using ZEngine.Platform;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

/// <summary>The game's input map file on an injected keyboard and gamepad, up to the recorded input frame.</summary>
public sealed class InputMapFileTests
{
    private static readonly IGame _game = TestGame.Game;

    private static ActionInput LoadActions() => new(InputMap.Parse(_game.InputMap!, CreatureScenes.Load(_game.InputMap!), _game.Controls));

    private sealed class Source(ActionInput actions, float yaw) : IInputSource
    {
        public float ViewYaw => yaw;

        public bool Button(string id) => actions.IsDownOrTapped(id);

        public float Axis(string id) => actions.Axis(id);

        public Vector2 Axis2D(string id) => actions.Axis2D(id);
    }

    [Fact]
    public void EveryActionIsBoundOnKeyboardAndGamepad()
    {
        Assert.Empty(LoadActions().Map.UnboundActions);
        var file = CreatureScenes.Load(_game.InputMap!);
        foreach (var id in _game.Controls.Concat(UiActions.All).Select(action => action.Id))
        {
            // The camera is turned with the mouse (right button held, read by the host), not with keys.
            if (id != _game.LookControl)
                Assert.Contains(file.Keys, key => key.StartsWith("key.", StringComparison.Ordinal) && key.EndsWith("." + id, StringComparison.Ordinal));
            Assert.True(file.TryGetString("pad." + id, out _), $"no gamepad control for {id}");
        }
    }

    /// <summary>The right stick is the look action, which the host reads for the camera; the simulation's frame does not change with it.</summary>
    [Fact]
    public void TheRightStickLooksAndDoesNotReachTheSimulation()
    {
        Assert.Equal(PlayerControls.Look, _game.LookControl);
        var input = new Input { Gamepad = new GamepadState() };
        input.Gamepad.SetAxis(SDL_GamepadAxis.SDL_GAMEPAD_AXIS_RIGHTX, 1f);
        var actions = LoadActions();
        actions.Update(input, 1.0 / 60.0);
        Assert.Equal(Vector2.UnitX, actions.Axis2D(_game.LookControl!));
        Assert.Equal(InputFrame.Neutral(_game.Input), _game.SampleInput(new Source(actions, 0f)));
        // A menu takes the stick away from the camera as well.
        actions.Context = InputContext.Menu;
        actions.Update(input, 1.0 / 60.0);
        Assert.Equal(Vector2.Zero, actions.Axis2D(_game.LookControl!));
    }

    /// <summary>The keyboard feels as before the input map: the frame equals the old direct key reading for every key combination and view.</summary>
    [Fact]
    public void ArrowsAndSpaceGiveTheSameFrameAsTheOldHostMapping()
    {
        (SDL_Scancode Key, Vector2 Direction)[] arrows = [(SDL_Scancode.SDL_SCANCODE_UP, Vector2.UnitY), (SDL_Scancode.SDL_SCANCODE_DOWN, -Vector2.UnitY), (SDL_Scancode.SDL_SCANCODE_LEFT, -Vector2.UnitX), (SDL_Scancode.SDL_SCANCODE_RIGHT, Vector2.UnitX)];
        for (var yaw = -3f; yaw <= 3f; yaw += 0.37f)
        {
            for (var keys = 0; keys < 32; keys++)
            {
                var input = new Input();
                var pushed = Vector2.Zero;
                for (var i = 0; i < arrows.Length; i++)
                {
                    if ((keys & 1 << i) == 0)
                        continue;
                    input.SetDown(arrows[i].Key, true);
                    pushed += arrows[i].Direction;
                }
                var jump = (keys & 16) != 0;
                input.SetDown(SDL_Scancode.SDL_SCANCODE_SPACE, jump);
                var actions = LoadActions();
                actions.Update(input, 1.0 / 60.0);
                var frame = _game.SampleInput(new Source(actions, yaw));

                var expected = OldMove(pushed, yaw);
                Assert.InRange(frame.GetAxis(PlaceholderActions.MoveX) - InputFrame.QuantizeAxis(expected.X), -1, 1);
                Assert.InRange(frame.GetAxis(PlaceholderActions.MoveZ) - InputFrame.QuantizeAxis(expected.Z), -1, 1);
                Assert.Equal(jump, frame.GetButton(PlaceholderActions.Jump));
                Assert.Equal(0, frame.GetAxis(WeatherActions.Rain));
            }
        }
    }

    // PlaySession.MapInput before the input map existed.
    private static Vector3 OldMove(Vector2 keys, float yaw)
    {
        var forward = MathUtil.ForwardFromYawPitch(yaw, 0f);
        forward.Y = 0f;
        forward = Vector3.Normalize(forward);
        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        var move = right * keys.X + forward * keys.Y;
        return move.Length() > 1f ? Vector3.Normalize(move) : move;
    }

    [Fact]
    public void TheGamepadMovesAndJumps()
    {
        var input = new Input { Gamepad = new GamepadState() };
        input.Gamepad.SetAxis(SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFTY, -1f); // pushed away from the player
        input.Gamepad.SetButton(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_SOUTH, true);
        var actions = LoadActions();
        actions.Update(input, 1.0 / 60.0);
        var frame = _game.SampleInput(new Source(actions, 0f)); // yaw 0 looks down -Z
        Assert.Equal<short>(-InputFrame.AxisMax, frame.GetAxis(PlaceholderActions.MoveZ));
        Assert.Equal<short>(0, frame.GetAxis(PlaceholderActions.MoveX));
        Assert.True(frame.GetButton(PlaceholderActions.Jump));

        actions.Context = InputContext.Menu;
        Assert.Equal(InputFrame.Neutral(_game.Input), _game.SampleInput(new Source(actions, 0f)));
    }

    /// <summary>Replay text from before 2D axes and the input map reads to the same values and is written back byte for byte.</summary>
    [Fact]
    public void AnOldReplayIsUnchanged()
    {
        const string text = "# ZEngine replay. Format: docs/模拟状态与回放格式.md\nreplay.format = 1\nreplay.seed = 1\nreplay.start = seed\nreplay.tick_rate = 60\nreplay.ticks = 90\n\ninput.000000.player.move_x = 32767\ninput.000010.weather.rain = 16384\ninput.000040.player.jump = 1\ninput.000041.player.jump = 0\ninput.000060.player.move_x = 0\ninput.000060.player.move_z = -32767\n";
        var replay = Replay.Parse(_game, text);
        Assert.Equal<short>(InputFrame.AxisMax, replay.Inputs[59].GetAxis(PlaceholderActions.MoveX));
        Assert.Equal<short>(-InputFrame.AxisMax, replay.Inputs[89].GetAxis(PlaceholderActions.MoveZ));
        Assert.Equal<short>(16384, replay.Inputs[89].GetAxis(WeatherActions.Rain));
        Assert.True(replay.Inputs[40].GetButton(PlaceholderActions.Jump));
        Assert.Equal(text, replay.ToText());
        using var world = replay.Run(_game);
        Assert.Equal(1, world.Point.Jumps);
        Assert.True(world.Get<WeatherField>()!.Weather.Rain > 0f);
    }
}
