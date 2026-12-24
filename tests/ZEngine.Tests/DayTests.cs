using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>The clock (docs/昼夜系统.md): how it goes, how it is set and held, its state, and when it is night.</summary>
public sealed class DayTests
{
    private static readonly InputLayout _layout = new([new InputAction(DayActions.Hour, InputKind.Axis), new InputAction(DayActions.Hold, InputKind.Button)]);
    private static readonly WorldModuleRegistry _modules = new WorldModuleRegistry().RegisterEngineModules();

    private static World NewWorld(DayRates? rates = null, InputLayout? layout = null)
    {
        var world = new World(1, FixedTimestep.DefaultTickRate, layout ?? _layout);
        world.AddModule(new DayField { Rates = rates ?? DayRates.Default });
        return world;
    }

    private static DayField DayOf(World world) => world.Get<DayField>()!;

    private static World Run(World world, int ticks, float? hour = null, bool isHeld = false)
    {
        for (var i = 0; i < ticks; i++)
            world.Step(DayActions.Set(InputFrame.Neutral(world.Layout), hour, isHeld));
        return world;
    }

    [Fact]
    public void AnHourOfTheDayIsAMinuteOfPlay()
    {
        using var world = NewWorld();
        Assert.Equal(DayField.Noon, DayOf(world).Hour);
        Run(world, 60 * FixedTimestep.DefaultTickRate);
        Assert.Equal(13f, DayOf(world).Hour, 5);
        Run(world, 12 * 60 * FixedTimestep.DefaultTickRate);
        Assert.Equal(1f, DayOf(world).Hour, 5);
    }

    [Fact]
    public void TheClockIsSetAndHeldByInput()
    {
        using var world = Run(NewWorld(), 1, 20.5f);
        Assert.Equal(20.5f, DayOf(world).Hour, 3);
        Run(world, 600, isHeld: true);
        Assert.Equal(20.5f, DayOf(world).Hour, 3);
        Run(world, 60 * FixedTimestep.DefaultTickRate);
        Assert.Equal(21.5f, DayOf(world).Hour, 3);
        foreach (var midnight in (ReadOnlySpan<float>)[0f, 24f])
        {
            Run(world, 1, midnight);
            Assert.Equal(0f, DayOf(world).Hour);
        }
    }

    [Fact]
    public void WithoutItsInputsOrALengthTheClockStillWorks()
    {
        using var plain = Run(NewWorld(layout: new InputLayout([new InputAction("test.other", InputKind.Axis)])), 60 * FixedTimestep.DefaultTickRate, 3f);
        Assert.Equal(13f, DayOf(plain).Hour, 5);
        using var still = Run(NewWorld(new DayRates { LengthSeconds = 0f }), 1, 6f);
        Run(still, 1000);
        Assert.Equal(6f, DayOf(still).Hour, 3);
    }

    [Fact]
    public void TheHourAndTheRatesAreInTheState()
    {
        using var world = Run(NewWorld(new DayRates { LengthSeconds = 100f, DuskStart = 15f }), 1, 14f);
        Run(world, 777);
        var text = world.ExportState();
        using var copy = World.ImportState(text, _layout, _modules);
        Assert.Equal((DayOf(world).Hour, DayOf(world).Night, DayOf(world).Rates), (DayOf(copy).Hour, DayOf(copy).Night, DayOf(copy).Rates));
        Assert.Equal(Run(world, 500).ExportState(), Run(copy, 500).ExportState());
    }

    [Fact]
    public void NightComesAndGoesSmoothly()
    {
        var times = DayTimes.Default;
        Assert.Equal((1f, 1f, 0f, 0f, 1f), (times.Night(0f), times.Night(5f), times.Night(7f), times.Night(18f), times.Night(20f)));
        Assert.Equal(0.5f, times.Night(6f), 5);
        Assert.Equal(0.5f, times.Night(19f), 5);
        for (var hour = 0f; hour < 24f; hour += 0.01f)
            Assert.InRange(MathF.Abs(times.Night(hour + 0.01f) - times.Night(hour)), 0f, 0.01f);
    }

    [Theory]
    [InlineData("day.rates.dawn_end = 4\n")]
    [InlineData("day.rates.dusk_end = 25\n")]
    [InlineData("day.rates.dusk_start = 6\n")]
    [InlineData("day.rates.dawn_start = nan\n")]
    public void HoursOutOfOrderAreRefused(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out _));
        Assert.Throws<FormatException>(() => DayRates.Read(file));
    }

    [Fact]
    public void TheEngineFileSaysTheDefaults()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "ZEngine.slnx")))
            root = root.Parent!;
        var path = Path.Combine(root.FullName, "src", "ZEngine.Runtime", "Defaults", "weather.params");
        Assert.Equal(DayRates.Default, DayRates.Read(ParamFile.Load(path)));
        Assert.Contains("day.rates.length_seconds", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void ASceneSaysWhenItStartsAndWhetherTheClockGoesOn()
    {
        static ParamFile Parse(string text)
        {
            Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
            return file;
        }

        Assert.Equal((null, false), RenderSettings.ReadDay(Parse("")));
        Assert.Equal((22.5f, true), RenderSettings.ReadDay(Parse("day.hour = 22.5\nday.flow = 0\n")));
        var settings = new RenderSettings();
        settings.Apply(Parse("day.hour = 22.5\n"));
        Assert.Equal(1f, settings.DayTimes.Night(settings.DayHour));
        Assert.False(settings.IsDayHeld);
        settings.Apply(Parse("day.flow = 0\n"));
        Assert.Equal((22.5f, true), (settings.DayHour, settings.IsDayHeld));
    }
}
