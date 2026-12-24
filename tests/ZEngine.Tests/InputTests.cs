using System.Numerics;
using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Tests;

public sealed class InputTests
{
    [Fact]
    public void QuantizeAxis()
    {
        Assert.Equal<short>(32767, InputFrame.QuantizeAxis(1f));
        Assert.Equal<short>(-32767, InputFrame.QuantizeAxis(-1f));
        Assert.Equal<short>(0, InputFrame.QuantizeAxis(0f));
        Assert.Equal<short>(32767, InputFrame.QuantizeAxis(2f));
        Assert.Equal<short>(-32767, InputFrame.QuantizeAxis(-5f));
        Assert.Equal<short>(0, InputFrame.QuantizeAxis(float.NaN));
        Assert.Equal<short>(16384, InputFrame.QuantizeAxis(0.5f));
        Assert.Equal(1f, InputFrame.AxisToFloat(32767));
        Assert.Equal(-1f, InputFrame.AxisToFloat(-32767));
    }

    [Fact]
    public void LayoutSortsAndValidatesIds()
    {
        var layout = new InputLayout([new InputAction("b.y", InputKind.Button), new InputAction("a.x", InputKind.Axis)]);
        Assert.Equal("a.x", layout.Actions[0].Id);
        Assert.Equal(1, layout.IndexOf("b.y"));
        Assert.Equal(-1, layout.IndexOf("nope.x"));

        foreach (var id in new[] { "jump", "Player.jump", "player..jump", "player.1jump", "player.ju mp" })
            Assert.Throws<ArgumentException>(() => new InputLayout([new InputAction(id, InputKind.Button)]));
        Assert.Throws<ArgumentException>(() => new InputLayout([new InputAction("a.x", InputKind.Button), new InputAction("a.x", InputKind.Axis)]));
    }

    [Fact]
    public void FrameValuesAndValidation()
    {
        var frame = InputFrame.Neutral(FakeGame.Instance.Input);
        Assert.True(frame.WithButton(FakeGame.Jump, true).GetButton(FakeGame.Jump));
        Assert.Equal<short>(-123, frame.WithAxis(FakeGame.MoveX, (short)-123).GetAxis(FakeGame.MoveX));
        Assert.Equal<short>(16384, frame.WithAxis(FakeGame.MoveX, 0.5f).GetAxis(FakeGame.MoveX));
        Assert.False(frame.GetButton(FakeGame.Jump));
        Assert.Equal<short>(0, frame.GetAxis(FakeGame.MoveX));

        Assert.Throws<ArgumentException>(() => frame.GetButton(FakeGame.MoveX));
        Assert.Throws<ArgumentException>(() => frame.GetAxis("fake.unknown"));
        var jumpIndex = FakeGame.Instance.Input.IndexOf(FakeGame.Jump);
        Assert.Throws<ArgumentOutOfRangeException>(() => frame.WithValue(jumpIndex, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => frame.WithAxis(FakeGame.MoveX, short.MinValue));
    }

    [Fact]
    public void A2DAxisOwnsTwoSlots()
    {
        var layout = new InputLayout([new InputAction("a.jump", InputKind.Button), new InputAction("a.look", InputKind.Axis2D), new InputAction("a.zoom", InputKind.Axis)]);
        Assert.Equal(3, layout.Count);
        Assert.Equal(4, layout.SlotCount);
        Assert.Equal(1, layout.SlotOf(layout.IndexOf("a.look")));
        Assert.Equal(3, layout.SlotOf(layout.IndexOf("a.zoom")));
        Assert.Equal("a.look", layout.ActionOfSlot(2).Id);

        var frame = InputFrame.Neutral(layout).WithAxis2D("a.look", new Vector2(0.5f, -1f) * 0.5f).WithAxis("a.zoom", 1f);
        Assert.Equal<short>(8192, frame[1]);
        Assert.Equal<short>(-16384, frame[2]);
        Assert.Equal<short>(InputFrame.AxisMax, frame.GetAxis("a.zoom"));
        Assert.Throws<ArgumentException>(() => frame.GetAxis("a.look"));
        Assert.Throws<ArgumentException>(() => frame.GetAxis2D("a.zoom"));
    }

    [Fact]
    public void A2DAxisIsClampedToTheUnitDiscBeforeItIsQuantized()
    {
        var neutral = InputFrame.Neutral(FakeGame.Instance.Input);
        Assert.Equal(new Vector2(0f, 1f), neutral.WithAxis2D(FakeGame.Look, new Vector2(0f, 3f)).GetAxis2D(FakeGame.Look));
        var diagonal = neutral.WithAxis2D(FakeGame.Look, Vector2.One);
        var slot = FakeGame.Instance.Input.SlotOf(FakeGame.Instance.Input.IndexOf(FakeGame.Look));
        Assert.Equal<short>(23170, diagonal[slot]); // 32767 / sqrt 2
        Assert.Equal<short>(23170, diagonal[slot + 1]);
        Assert.Equal(neutral, neutral.WithAxis2D(FakeGame.Look, new Vector2(float.NaN, 1f)));
    }

    [Fact]
    public void AReplayWritesA2DAxisAsOneLine()
    {
        var neutral = InputFrame.Neutral(FakeGame.Instance.Input);
        InputFrame[] inputs = [neutral, neutral.WithAxis2D(FakeGame.Look, new Vector2(0.5f, 0f)), neutral.WithAxis2D(FakeGame.Look, new Vector2(0.5f, -0.25f)), neutral];
        var text = Replay.FromSeed(FakeGame.Instance, 1, 60, inputs).ToText();
        Assert.Contains("input.000001.fake.look = 16384 0\ninput.000002.fake.look = 16384 -8192\ninput.000003.fake.look = 0 0\n", text);
        var read = Replay.Parse(FakeGame.Instance, text);
        Assert.Equal(inputs, read.Inputs);
        Assert.Equal(text, read.ToText());
        foreach (var value in new[] { "16384", "1 2 3", "0.5 0", "40000 0", "-32768 0" })
            Assert.Contains("input.000001.fake.look", Assert.Throws<FormatException>(() => Replay.Parse(FakeGame.Instance, text.Replace("16384 0\n", value + "\n", StringComparison.Ordinal))).Message);
    }

    [Fact]
    public void FrameEquality()
    {
        var a = InputFrame.Neutral(FakeGame.Instance.Input).WithAxis(FakeGame.MoveX, (short)500).WithButton(FakeGame.Jump, true);
        var b = InputFrame.Neutral(FakeGame.Instance.Input).WithAxis(FakeGame.MoveX, (short)500).WithButton(FakeGame.Jump, true);
        var c = InputFrame.Neutral(FakeGame.Instance.Input).WithAxis(FakeGame.MoveX, (short)501).WithButton(FakeGame.Jump, true);
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void StepRejectsForeignLayout()
    {
        var foreign = new InputLayout(FakeGame.Instance.Input.Actions);
        var frame = InputFrame.Neutral(foreign);
        Assert.Throws<ArgumentException>(() => FakeGame.NewWorld(1).Step(frame));
    }
}
