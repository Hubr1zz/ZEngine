using ZEngine.Simulation;

namespace ZEngine.Games.Proto.Tests;

/// <summary>Regression for playtest feedback "holding space jumps higher than tapping it" (placeholder gameplay).</summary>
public class JumpHeightTests
{
    private static InputFrame Frame(bool jump) => InputFrame.Neutral(TestGame.Layout).WithButton(PlaceholderActions.Jump, jump);

    private static float TapApex()
    {
        var world = TestGame.NewWorld(7);
        var apex = 0f;
        for (var i = 0; i < 90; i++)
        {
            world.Step(Frame(i == 0));
            apex = Math.Max(apex, world.Point.Position.Y);
        }
        return apex;
    }

    [Fact]
    public void HeldJumpOnlyStartsFromTheGround()
    {
        var world = TestGame.NewWorld(7);
        var point = world.Point;
        var held = Frame(true);
        for (var i = 0; i < 600; i++)
        {
            var jumps = point.Jumps;
            var height = point.Position.Y;
            world.Step(held);
            if (point.Jumps != jumps)
                Assert.Equal(0f, height);
        }
        Assert.True(point.Jumps >= 5);
    }

    [Fact]
    public void HeldJumpsAreAsHighAsATap()
    {
        var tapApex = TapApex();
        Assert.True(tapApex > 1f);

        var world = TestGame.NewWorld(7);
        var held = Frame(true);
        var apex = 0f;
        var apexes = new List<float>();
        var point = world.Point;
        for (var i = 0; i < 600; i++)
        {
            var jumps = point.Jumps;
            world.Step(held);
            if (point.Jumps != jumps && i > 0)
            {
                apexes.Add(apex);
                apex = 0f;
            }
            apex = Math.Max(apex, point.Position.Y);
        }
        Assert.True(apexes.Count >= 4);
        foreach (var heldApex in apexes)
            Assert.Equal(tapApex, heldApex, 1e-4f);
    }
}
