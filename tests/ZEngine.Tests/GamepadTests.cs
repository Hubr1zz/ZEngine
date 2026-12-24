using System.Numerics;
using SDL;
using ZEngine.Core;
using ZEngine.Platform;
using static SDL.SDL3;

namespace ZEngine.Tests;

/// <summary>
/// Gamepads through SDL itself with virtual devices: real connect and disconnect events, real polling. Drivers for
/// hardware are switched off, so a gamepad plugged into the test machine does not take part.
/// </summary>
[Collection("Sdl")]
public sealed class GamepadTests : IDisposable
{
    private readonly StringWriter _log = new();
    private readonly Gamepads _gamepads;

    public GamepadTests()
    {
        SDL_SetHint(SDL_HINT_JOYSTICK_HIDAPI, "0"u8);
        SDL_SetHint(SDL_HINT_JOYSTICK_RAWINPUT, "0"u8);
        SDL_SetHint(SDL_HINT_JOYSTICK_DIRECTINPUT, "0"u8);
        SDL_SetHint(SDL_HINT_JOYSTICK_WGI, "0"u8);
        SDL_SetHint(SDL_HINT_JOYSTICK_GAMEINPUT, "0"u8);
        SDL_SetHint(SDL_HINT_XINPUT_ENABLED, "0"u8);
        _gamepads = new Gamepads(_log);
        Pump();
        Assert.Equal(0, _gamepads.Count);
    }

    public void Dispose()
    {
        _gamepads.Dispose();
        SDL_Quit();
    }

    private unsafe void Pump(bool focused = true)
    {
        SDL_Event e;
        while (SDL_PollEvent(&e))
            _gamepads.HandleEvent(e);
        _gamepads.Poll(focused);
    }

    private float LeftX => _gamepads.Active.Axis(SDL_GamepadAxis.SDL_GAMEPAD_AXIS_LEFTX);

    private bool South => _gamepads.Active.IsDown(SDL_GamepadButton.SDL_GAMEPAD_BUTTON_SOUTH);

    [Fact]
    public void PluggingInAndOutWhileRunning()
    {
        Assert.Null(_gamepads.ActiveName);
        var pad = new VirtualGamepad("First");
        Pump();
        Assert.Equal("First", _gamepads.ActiveName);
        pad.Set("south", Vector2.One);
        pad.Set("left_stick", new Vector2(0.75f, 0.5f));
        Pump();
        Assert.True(South);
        Assert.Equal(0.75f, LeftX, 3);

        pad.Dispose(); // pulled out with everything held: nothing stays pressed
        Pump();
        Assert.Equal(0, _gamepads.Count);
        Assert.Null(_gamepads.ActiveName);
        Assert.False(South);
        Assert.Equal(0f, LeftX);

        using var again = new VirtualGamepad("Second");
        Pump();
        Assert.Equal("Second", _gamepads.ActiveName);
        Assert.Contains("connected 'First'", _log.ToString());
        Assert.Contains("disconnected 'First'", _log.ToString());
    }

    [Fact]
    public void TheGamepadUsedLastIsActive()
    {
        using var first = new VirtualGamepad("First");
        using var second = new VirtualGamepad("Second");
        first.Set("left_stick", new Vector2(1f, 0f));
        Pump();
        Assert.Equal("First", _gamepads.ActiveName);
        second.Set("left_stick", new Vector2(0.2f, 0f)); // drift does not take over
        Pump();
        Assert.Equal("First", _gamepads.ActiveName);
        second.Set("south", Vector2.One);
        Pump();
        Assert.Equal("Second", _gamepads.ActiveName);
        first.Set("left_stick", new Vector2(0.95f, 0f)); // already held: jitter does not take it back
        Pump();
        Assert.Equal("Second", _gamepads.ActiveName);
        first.Set("east", Vector2.One);
        Pump();
        Assert.Equal("First", _gamepads.ActiveName);
        first.Dispose();
        Pump();
        Assert.Equal("Second", _gamepads.ActiveName);
        Assert.True(South);
    }

    [Fact]
    public void WithoutFocusEverythingIsReleased()
    {
        using var pad = new VirtualGamepad("Pad");
        Pump();
        pad.Set("south", Vector2.One);
        pad.Set("left_stick", new Vector2(1f, 0f));
        Pump();
        Assert.True(South);
        Pump(false);
        Assert.False(South);
        Assert.Equal(0f, LeftX);
        Pump();
        Assert.True(South);
    }

    [Fact]
    public void EveryPadControlReachesItsAction()
    {
        var button = new InputAction("test.button", InputKind.Button);
        var input = new Input();
        using var pad = new VirtualGamepad("Pad");
        Pump();
        foreach (var name in Control.Names(ControlDevice.Gamepad))
        {
            Assert.True(Control.TryParse(ControlDevice.Gamepad, name, out var control));
            if (control.Source is not (ControlSource.PadButton or ControlSource.PadTrigger))
                continue;
            Assert.True(ParamFile.TryParse($"pad.test.button = {name}\npad.deadzone.test.button = 0.5", out var file, out _));
            var actions = new ActionInput(InputMap.Parse("test.params", file, [button]));
            Assert.False(Pressed(actions), name);
            Assert.True(pad.Set(name, Vector2.One));
            Assert.True(Pressed(actions), name);
            pad.Set(name, Vector2.Zero);
            Assert.False(Pressed(actions), name);
        }

        bool Pressed(ActionInput actions)
        {
            Pump();
            input.Gamepad = _gamepads.Active;
            actions.Update(input, 1.0 / 60.0);
            return actions.IsDown(button.Id);
        }
    }

    [Fact]
    public void PushingTheStickUpIsPositiveY()
    {
        using var pad = new VirtualGamepad("Pad");
        Assert.True(pad.Set("right_stick", new Vector2(-0.5f, 1f)));
        Pump();
        Assert.True(Control.TryParse(ControlDevice.Gamepad, "right_stick", out var stick));
        var value = stick.Read(new Input { Gamepad = _gamepads.Active }, 0f);
        Assert.Equal(-0.5f, value.X, 3);
        Assert.Equal(1f, value.Y, 3);
        Assert.True(Control.TryParse(ControlDevice.Gamepad, "right_stick_up", out var up));
        Assert.Equal(1f, up.Read(new Input { Gamepad = _gamepads.Active }, 0f).X, 3);
        Assert.False(pad.Set("left_stick_press_hard", Vector2.One));
    }
}
