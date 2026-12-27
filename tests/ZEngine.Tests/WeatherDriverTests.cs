using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>Who decides the rain (docs/表现通道设计.md 第 2 节): the game's <see cref="IWeatherDriver"/>, overridden by the weather.rain axis.</summary>
public sealed class WeatherDriverTests
{
    private static readonly InputLayout _layout = new([new InputAction(WeatherActions.Rain, InputKind.Axis)]);
    private static readonly InputLayout _withoutAxis = new([new InputAction("test.other", InputKind.Button)]);

    /// <summary>A game module that wants rain in the second half of every 100 ticks.</summary>
    private sealed class Showers(float amount) : IWorldModule, IWeatherDriver
    {
        public const string ModuleId = "test.showers";

        public int Ticks { get; private set; }

        public string Id => ModuleId;

        public void Step(World world, InputFrame input) => Ticks++;

        public void Write(ParamWriter writer) => writer.Set("test.showers.ticks", Ticks.ToString());

        public float RainTarget(World world) => Ticks % 100 >= 50 ? amount : 0f;
    }

    private static World NewWorld(InputLayout layout, IWorldModule? driver, bool driverFirst = true)
    {
        var world = new World(1, FixedTimestep.DefaultTickRate, layout);
        if (driver != null && driverFirst)
            world.AddModule(driver);
        world.AddModule(new WeatherField());
        if (driver != null && !driverFirst)
            world.AddModule(driver);
        return world;
    }

    private static InputFrame Axis(World world, short value) => InputFrame.Neutral(world.Layout).WithAxis(WeatherActions.Rain, value);

    [Theory]
    [InlineData((short)0)]
    [InlineData((short)1)]
    [InlineData((short)16384)]
    [InlineData(InputFrame.AxisMax)]
    [InlineData((short)-1)]
    [InlineData((short)-InputFrame.AxisMax)]
    public void WithoutADriverTheAxisMeansWhatItAlwaysMeant(short axis)
    {
        using var world = NewWorld(_layout, null);
        var before = Math.Clamp(InputFrame.AxisToFloat(axis), 0f, 1f);
        Assert.Equal(before, Math.Clamp(WeatherField.Target(world, Axis(world, axis)), 0f, 1f));
    }

    [Fact]
    public void TheGameDecidesWhileTheAxisIsNeutral()
    {
        using var world = NewWorld(_layout, new Showers(0.7f));
        var neutral = InputFrame.Neutral(world.Layout);
        for (var i = 0; i < 49; i++)
            world.Step(neutral);
        Assert.Equal(0f, world.Get<WeatherField>()!.Weather.Rain);
        for (var i = 0; i < 40; i++)
            world.Step(neutral);
        Assert.True(world.Get<WeatherField>()!.Weather.Rain > 0.05f);
    }

    [Fact]
    public void AGameWithoutTheAxisStillGetsItsRain()
    {
        using var world = NewWorld(_withoutAxis, new Showers(1f));
        for (var i = 0; i < 99; i++)
            world.Step(InputFrame.Neutral(world.Layout));
        Assert.True(world.Get<WeatherField>()!.Weather.Rain > 0.05f);
    }

    [Fact]
    public void TheDeveloperOverridesTheGameBothWays()
    {
        using var world = NewWorld(_layout, new Showers(0.7f));
        // Dry spell of the game: the override rains anyway.
        Assert.Equal(0.25f, WeatherField.Target(world, Axis(world, WeatherField.OverrideAxis(0.25f))), 3);
        for (var i = 0; i < 60; i++)
            world.Step(Axis(world, WeatherField.OverrideAxis(0f)));
        // The game rains now (tick 60 of 100): the override keeps it dry.
        Assert.Equal(0.7f, WeatherField.Target(world, InputFrame.Neutral(world.Layout)));
        Assert.Equal(0f, WeatherField.Target(world, Axis(world, WeatherField.OverrideAxis(0f))));
        Assert.Equal(0f, world.Get<WeatherField>()!.Weather.Rain);
    }

    [Fact]
    public void AnOverrideNeverRoundsToNoOverride()
    {
        Assert.Equal((short)-InputFrame.AxisMax, WeatherField.OverrideAxis(0f));
        Assert.Equal((short)-InputFrame.AxisMax, WeatherField.OverrideAxis(-1f));
        Assert.Equal((short)-InputFrame.AxisMax, WeatherField.OverrideAxis(float.NaN));
        Assert.Equal((short)1, WeatherField.OverrideAxis(1e-7f));
        Assert.Equal((short)16384, WeatherField.OverrideAxis(0.5f));
        Assert.Equal(InputFrame.AxisMax, WeatherField.OverrideAxis(3f));
    }

    [Fact]
    public void ADriverAddsNothingToTheWeatherState()
    {
        using var plain = NewWorld(_layout, null);
        using var driven = NewWorld(_layout, new Showers(0f));
        var plainWriter = new ParamWriter();
        var drivenWriter = new ParamWriter();
        plain.Get<WeatherField>()!.Write(plainWriter);
        driven.Get<WeatherField>()!.Write(drivenWriter);
        Assert.Equal(plainWriter.ToString(), drivenWriter.ToString());
    }

    [Fact]
    public void ADriverThatAnswersNonsenseGivesNoRain()
    {
        using var world = NewWorld(_layout, new Showers(float.NaN));
        for (var i = 0; i < 80; i++)
            world.Step(InputFrame.Neutral(world.Layout));
        Assert.Equal(0f, world.Get<WeatherField>()!.Weather.Rain);
    }

    [Fact]
    public void ADriverAfterTheWeatherIsHeardOneTickLaterAndStillTheSameEveryRun()
    {
        using var first = NewWorld(_layout, new Showers(1f), driverFirst: false);
        using var second = NewWorld(_layout, new Showers(1f), driverFirst: false);
        for (var i = 0; i < 120; i++)
        {
            first.Step(InputFrame.Neutral(first.Layout));
            second.Step(InputFrame.Neutral(second.Layout));
        }
        Assert.Equal(first.ComputeHash(), second.ComputeHash());
        Assert.True(first.Get<WeatherField>()!.Weather.Rain > 0f);
    }
}
