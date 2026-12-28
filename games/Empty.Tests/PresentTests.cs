using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Games.Empty.Tests;

/// <summary>
/// The empty game as first user of what a game shows of its world (docs/表现通道设计.md): the rain of a scene with a
/// <c>rain_cycle</c>, the call of a wanderer that sets off, a <c>spout</c> that goes on and off; and that showing changes nothing.
/// </summary>
public sealed class PresentTests
{
    private const string ScenePath = "games/Empty/assets/scenes/present/present.scene";

    /// <summary>The scene of the examples in small: flat ground, the player, a wanderer, one spout, a second of dry and a second of rain.</summary>
    internal const string Short = """
        entity.terrain.terrain.amplitude = 0
        entity.terrain.terrain.size = 24

        entity.hero.transform.position = 4 0 4
        entity.hero.creature.plan = games/Empty/assets/creatures/lizard.params
        entity.hero.player.pace = 1

        entity.walker.transform.position = -2 0 2
        entity.walker.creature.plan = games/Empty/assets/creatures/lizard.params
        entity.walker.wander.radius = 3
        entity.walker.wander.pause = 0.5

        entity.drip.emitter.type = testbed/assets/particles/drip.particle
        entity.drip.spout.on_seconds = 1
        entity.drip.spout.off_seconds = 2

        entity.weather.rain_cycle.dry_seconds = 1
        entity.weather.rain_cycle.rain_seconds = 1
        entity.weather.rain_cycle.amount = 0.7
        """;

    private const int Rate = FixedTimestep.DefaultTickRate;

    private static readonly EmptyGame _game = new();
    private static readonly ComponentRegistry _registry = CreateRegistry();

    private static string Root { get; } = FindRoot();

    private static ComponentRegistry CreateRegistry()
    {
        var registry = new ComponentRegistry();
        CoreComponents.Register(registry);
        RenderComponents.Register(registry);
        AudioComponents.Register(registry);
        SimulationComponents.Register(registry);
        _game.RegisterComponents(registry);
        return registry;
    }

    private static string FindRoot()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "ZEngine.slnx")))
            folder = Path.GetDirectoryName(folder) ?? throw new InvalidOperationException("ZEngine.slnx not found above the test binaries");
        return folder;
    }

    internal static World NewWorld(string text) => NewWorld(ComposedScene.Compose([SceneFile.Parse(text, "present.scene", _registry)], new PrefabLibrary(_registry)));

    private static World NewWorld(ComposedScene scene) => _game.CreateSceneWorld(scene, 3, Rate, path => ParamFile.Load(Path.Combine(Root, path)));

    private static InputFrame Still => InputFrame.Neutral(EmptyActions.Layout);

    /// <summary>What the game said in one asking.</summary>
    private sealed class Told : IPresentation
    {
        public List<(string Id, Vector3 Position, int Source)> Events { get; } = [];

        public Dictionary<string, float> Emitters { get; } = new(StringComparer.Ordinal);

        public void Event(string id, Vector3 position, float strength = 1f, int source = 0) => Events.Add((id, position, source));

        public void Light(string entity, in LightChange change) => Assert.Fail($"the empty game changes no lamp ({entity})");

        public void Object(string entity, Vector3 position, Quaternion rotation, bool isJump = false) => Assert.Fail($"the empty game moves nothing ({entity})");

        public void Emitter(string entity, in EmitterChange change) => Emitters.Add(entity, change.Share);

        public Dictionary<string, bool?> Sources { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, float> Situations { get; } = new(StringComparer.Ordinal);

        public void Source(string entity, in SourceChange change) => Sources.Add(entity, change.On);

        public void Sound(string id, int source, Vector3 position, float volume = 1f) => Assert.Fail($"the empty game keeps up no sound ({id})");

        public void Music(string situation, float level = 1f) => Situations.Add(situation, level);
    }

    private static Told Ask(World world)
    {
        var told = new Told();
        _game.Present(world, told);
        return told;
    }

    [Fact]
    public void TheSceneOfTheExamplesGetsEveryModule()
    {
        using var world = NewWorld(ComposedScene.Load(Path.Combine(Root, ScenePath), new PrefabLibrary(_registry)));
        Assert.Equal([EmptyRain.ModuleId, WeatherField.ModuleId, EmptySpouts.ModuleId, CreatureField.ModuleId, EmptyBrain.ModuleId], world.Modules.Select(module => module.Id));
        Assert.Equal(1, world.Get<EmptySpouts>()!.Count);
        Assert.NotNull(_game.PlayerCreature(world));
    }

    [Fact]
    public void WithoutARainCycleAWorldHasNoWeather()
    {
        using var world = NewWorld("entity.terrain.terrain.size = 8\nentity.hero.creature.plan = games/Empty/assets/creatures/lizard.params\n");
        Assert.Equal([CreatureField.ModuleId, EmptyBrain.ModuleId], world.Modules.Select(module => module.Id));
        var two = Assert.Throws<FormatException>(() => NewWorld("entity.a.rain_cycle.amount = 1\nentity.b.rain_cycle.amount = 1\n"));
        Assert.Contains("entity.a and entity.b both have a rain_cycle", two.Message);
    }

    [Fact]
    public void WeatherAndSpoutsNeedNoCreatureInTheScene()
    {
        static ComposedScene Scene(string text) => ComposedScene.Compose([SceneFile.Parse(text, "bare.scene", _registry)], new PrefabLibrary(_registry));
        var bare = Scene("entity.weather.rain_cycle.amount = 0.5\nentity.drip.emitter.type = testbed/assets/particles/drip.particle\nentity.drip.spout.on_seconds = 1\n");
        Assert.True(_game.BuildsWorldFrom(bare));
        using var world = NewWorld(bare);
        Assert.Equal([EmptyRain.ModuleId, WeatherField.ModuleId, EmptySpouts.ModuleId], world.Modules.Select(module => module.Id));
        // A scene with nothing of the game's stays in the plain world, as before.
        Assert.False(_game.BuildsWorldFrom(Scene("entity.box.box.size = 1 1 1\n")));
    }

    [Fact]
    public void TheRainComesAndGoesAndTheDeveloperCanOverrideIt()
    {
        using var world = NewWorld(Short);
        var rain = world.Get<EmptyRain>()!;
        var weather = world.Get<WeatherField>()!;
        var heaviest = 0f;
        for (var tick = 1; tick <= 3 * Rate; tick++)
        {
            world.Step(Still);
            // A second dry, a second of rain, and dry again.
            Assert.Equal(tick % (2 * Rate) >= Rate ? 0.7f : 0f, rain.RainTarget(world));
            heaviest = MathF.Max(heaviest, weather.Weather.Rain);
        }
        Assert.InRange(heaviest, 0.05f, 0.7f);

        // The third second is the start of the second rain.
        Assert.Equal(0.7f, WeatherField.Target(world, Still));
        Assert.Equal(0f, WeatherField.Target(world, Still.WithAxis(WeatherActions.Rain, WeatherField.OverrideAxis(0f))));
        Assert.Equal(1f, WeatherField.Target(world, Still.WithAxis(WeatherActions.Rain, WeatherField.OverrideAxis(1f))));
    }

    [Fact]
    public void AWandererCallsOnceEachTimeItSetsOff()
    {
        using var world = NewWorld(Short);
        var field = world.Get<CreatureField>()!;
        var walker = field.HandleAt(1);
        Assert.True(world.Get<EmptyBrain>()!.IsWanderer(walker));
        var calls = new List<long>();
        var before = field.Creatures[walker].Center;
        for (var tick = 0; tick < 30 * Rate; tick++)
        {
            world.Step(Still);
            foreach (var (id, position, source) in Ask(world).Events)
            {
                Assert.Equal(EmptyBrain.Call, id);
                Assert.Equal(walker.Index, source);
                Assert.Equal(field.Creatures[walker].Center, position);
                calls.Add(world.Tick);
            }
        }
        // It rests half a second before every walk, so two calls are at least that far apart; and it did walk.
        Assert.InRange(calls.Count, 3, 60);
        Assert.All(calls.Zip(calls.Skip(1)), pair => Assert.True(pair.Second - pair.First > Rate / 2, $"calls at ticks {pair.First} and {pair.Second}"));
        Assert.NotEqual(before, field.Creatures[walker].Center);
        // Asking again without a tick tells the same: nothing is kept by the asking.
        Assert.Equal(Ask(world).Events, Ask(world).Events);
    }

    [Fact]
    public void ASpoutIsOffForItsSecondsAndOtherwiseAsItsText()
    {
        using var world = NewWorld(Short);
        var spouts = world.Get<EmptySpouts>()!;
        for (var tick = 1; tick <= 7 * Rate; tick++)
        {
            world.Step(Still);
            var isOn = tick % (3 * Rate) < Rate;
            Assert.Equal(isOn, spouts.IsOn(world, 0));
            var told = Ask(world);
            // This one has no sound of its own.
            Assert.Empty(told.Sources);
            if (isOn)
                Assert.Empty(told.Emitters);
            else
                Assert.Equal(0f, Assert.Single(told.Emitters, pair => pair.Key == "entity.drip").Value);
        }
    }

    [Fact]
    public void TheSoundOfASpoutGoesWithIt()
    {
        using var world = NewWorld(Short + "\nentity.drip.sound_source.sound = x.sound\n");
        for (var tick = 1; tick <= 4 * Rate; tick++)
        {
            world.Step(Still);
            var told = Ask(world).Sources;
            Assert.Equal(tick % (3 * Rate) >= Rate, told.TryGetValue("entity.drip", out var isOn) && isOn == false);
        }
    }

    [Fact]
    public void AWandererNearbyIsADanger()
    {
        // Seven meters apart at the start, and the wanderer stays within three of its place.
        using var world = NewWorld(Short);
        var field = world.Get<CreatureField>()!;
        for (var tick = 0; tick < 10 * Rate; tick++)
        {
            world.Step(Still);
            var distance = Vector3.Distance(field.Creatures[0].Center, field.Creatures[1].Center);
            Assert.Equal(Math.Clamp((10f - distance) / 8f, 0f, 1f), Ask(world).Situations.GetValueOrDefault(EmptyBrain.Danger), 0.0001f);
        }
        Assert.True(Ask(world).Situations.ContainsKey(EmptyBrain.Danger));
    }

    [Fact]
    public void ShowingAWorldDoesNotChangeIt()
    {
        using var shown = NewWorld(Short);
        using var unseen = NewWorld(Short);
        for (var tick = 0; tick < 10 * Rate; tick++)
        {
            var input = Still.WithAxis(EmptyActions.MoveX, tick % 200 < 100 ? 1f : -0.5f);
            shown.Step(input);
            unseen.Step(input);
            Ask(shown);
        }
        Assert.Equal(unseen.ComputeHash(), shown.ComputeHash());
        Assert.Equal(unseen.ExportState(), shown.ExportState());
    }
}
