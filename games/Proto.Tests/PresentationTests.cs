using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Runtime;
using ZEngine.Simulation;
using ZEngine.Tests;

namespace ZEngine.Games.Proto.Tests;

/// <summary>
/// The way from a game to what is seen and heard (docs/表现通道设计.md): <see cref="IGame.Present"/> into the runtime's
/// <see cref="Presentation"/>. Events are heard after a tick and never otherwise, nothing reaches back into the world, and a
/// steady tick allocates nothing.
/// </summary>
public sealed class PresentationTests
{
    private const string Chirp = "test.chirp";
    private const string Hum = "test.hum";
    private const string Lost = "test.lost";

    /// <summary>The prototype game showing what <paramref name="present"/> says.</summary>
    private sealed class Showing(IGame game, Action<World, IPresentation> present) : IGame
    {
        public int Asked { get; private set; }

        public string Name => game.Name;

        public InputLayout Input => game.Input;

        public WorldModuleRegistry Modules => game.Modules;

        public string AssetRoot => game.AssetRoot;

        public IReadOnlyDictionary<string, string> Scenes => game.Scenes;

        public World CreateWorld(ulong seed, int tickRate) => game.CreateWorld(seed, tickRate);

        public World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load) => game.CreateSceneWorld(scene, seed, tickRate, load);

        public InputFrame SampleInput(IInputSource source) => game.SampleInput(source);

        public void Present(World world, IPresentation show)
        {
            Asked++;
            present(world, show);
        }
    }

    private static readonly string Thud = OfflineAudio.Sound("gen:thud 90 0.12");

    private static AudioMix Mix => AudioMix.Default with { Events = new Dictionary<string, string> { [Chirp] = "footstep", [Lost] = "no_such_sound", [CreatureSounds.FootDown] = "footstep" } };

    /// <summary>No device (nothing plays) with the game's sounds; <see cref="Chirp"/> has a sound, <see cref="Lost"/> one that does not exist, <see cref="Hum"/> none.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly NullAudioBackend _backend = new();
        private readonly SoundBank _bank;

        public Rig()
        {
            _bank = new SoundBank(_backend, Path.Combine(CreatureScenes.Root, TestGame.Game.AssetRoot, "audio", "sounds"), TextWriter.Null);
            System = new AudioSystem(_backend, _bank, TextWriter.Null);
            System.SetMix(Mix);
            System.Update(default, -Vector3.UnitZ, Vector3.UnitY, 1f / 60f);
        }

        public AudioSystem System { get; }

        public void Dispose()
        {
            System.Dispose();
            _bank.Dispose();
            _backend.Dispose();
        }
    }

    private static PresentedEvent[] RecentOf(Presentation presentation)
    {
        var events = new PresentedEvent[Presentation.RecentCapacity];
        return events[..presentation.Recent(events)];
    }

    [MiniaudioFact]
    public void AnEventPlaysItsSound()
    {
        using var audio = new OfflineAudio(("footstep", Thud));
        audio.System.SetMix(Mix);
        using var world = TestGame.NewWorld(1);
        var presentation = new Presentation(new Showing(TestGame.Game, (_, show) => show.Event(Chirp, new Vector3(1f, 0f, 0f))), null, TextWriter.Null) { Audio = audio.System };
        audio.Frame();
        world.Step(InputFrame.Neutral(TestGame.Layout));
        presentation.AfterTick(world);
        Assert.Equal(PostResult.Played, RecentOf(presentation)[0].Sound);
        Assert.Equal(1, audio.System.Started);
        Assert.True(OfflineAudio.Rms(audio.Run(0.3f), 0, 0f, 0.3f) > 0.001f, "the event was not heard");
    }

    [Fact]
    public void TheEventsOfATickGoToTheAudioAndAreRemembered()
    {
        using var rig = new Rig();
        using var world = TestGame.NewWorld(1);
        var game = new Showing(TestGame.Game, (_, show) =>
        {
            show.Event(Chirp, new Vector3(1f, 0f, 0f), 0.5f, 7);
            show.Event(Hum, Vector3.Zero);
            show.Event(Lost, Vector3.Zero);
            show.Event(Chirp, Vector3.Zero, 0f);
        });
        var log = new StringWriter();
        var presentation = new Presentation(game, null, log) { Audio = rig.System };
        for (var i = 0; i < 2; i++)
        {
            world.Step(InputFrame.Neutral(TestGame.Layout));
            presentation.AfterTick(world);
        }
        Assert.Equal(2, game.Asked);
        Assert.Equal(8, presentation.EventCount);
        var recent = RecentOf(presentation);
        Assert.Equal(new PresentedEvent(2, Chirp, Vector3.Zero, 0f, 0, PostResult.Inaudible, false), recent[0]);
        Assert.Equal(PostResult.NoSound, recent[1].Sound);
        Assert.Equal(PostResult.Unmapped, recent[2].Sound);
        Assert.Equal(new PresentedEvent(2, Chirp, new Vector3(1f, 0f, 0f), 0.5f, 7, PostResult.NoDevice, false), recent[3]);
        Assert.Equal(1, recent[7].Tick);
        // Said once what to write where, not every tick.
        Assert.Single(log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains($"audio.event.{Hum}", log.ToString());
    }

    [Fact]
    public void WithoutAudioEventsAreStillRemembered()
    {
        using var world = TestGame.NewWorld(1);
        var presentation = new Presentation(new Showing(TestGame.Game, (_, show) => show.Event(Chirp, Vector3.Zero)), null, TextWriter.Null);
        world.Step(InputFrame.Neutral(TestGame.Layout));
        presentation.AfterTick(world);
        Assert.Equal(new PresentedEvent(1, Chirp, Vector3.Zero, 1f, 0, null, false), Assert.Single(RecentOf(presentation)));
    }

    [Fact]
    public void WithoutATickNothingIsHeard()
    {
        using var rig = new Rig();
        using var world = TestGame.NewWorld(1);
        var game = new Showing(TestGame.Game, (_, show) => show.Event(Chirp, Vector3.Zero));
        var presentation = new Presentation(game, null, TextWriter.Null) { Audio = rig.System };
        // A new picture, a fast-forwarded replay, a hot reload: the game is asked how things are, what happened before is over.
        presentation.Frame(world, 0f);
        presentation.Refresh(world);
        presentation.Invalidate();
        presentation.Frame(world, 0.5f);
        Assert.Equal(3, game.Asked);
        // A frame of a picture that knows everything asks nothing.
        presentation.Frame(world, 0.7f);
        Assert.Equal(3, game.Asked);
        Assert.Equal(0, presentation.EventCount);
        Assert.Equal(0, rig.System.Started);
    }

    [Fact]
    public void ATickWithTooManyEventsDropsTheRestAndSaysSoOnce()
    {
        using var rig = new Rig();
        using var world = TestGame.NewWorld(1);
        var game = new Showing(TestGame.Game, (_, show) =>
        {
            for (var i = 0; i < Presentation.MaxEventsPerTick + 44; i++)
                show.Event(Hum, Vector3.Zero, 1f, i);
        });
        var log = new StringWriter();
        var presentation = new Presentation(game, null, log) { Audio = rig.System };
        for (var i = 0; i < 2; i++)
        {
            world.Step(InputFrame.Neutral(TestGame.Layout));
            presentation.AfterTick(world);
        }
        Assert.Equal(88, presentation.Dropped);
        Assert.True(RecentOf(presentation)[0].IsDropped);
        Assert.Single(log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries), line => line.Contains("more than"));
    }

    [Fact]
    public void OnlyTheLastEventsAreKept()
    {
        using var world = TestGame.NewWorld(1);
        var presentation = new Presentation(new Showing(TestGame.Game, (_, show) => show.Event(Chirp, Vector3.Zero)), null, TextWriter.Null);
        for (var i = 0; i < Presentation.RecentCapacity + 44; i++)
        {
            world.Step(InputFrame.Neutral(TestGame.Layout));
            presentation.AfterTick(world);
        }
        var recent = RecentOf(presentation);
        Assert.Equal(Presentation.RecentCapacity, recent.Length);
        Assert.Equal(world.Tick, recent[0].Tick);
        Assert.Equal(45, recent[^1].Tick);
        var few = new PresentedEvent[3];
        Assert.Equal(3, presentation.Recent(few));
        Assert.Equal(world.Tick - 2, few[2].Tick);
    }

    [Fact]
    public void LampsAndThingsOfASingleSceneAreRefusedOnce()
    {
        using var world = TestGame.NewWorld(1);
        var game = new Showing(TestGame.Game, (_, show) =>
        {
            show.Light("entity.lamp", new LightChange { Brightness = 0f });
            show.Object("entity.crate", Vector3.One, Quaternion.Identity);
        });
        var log = new StringWriter();
        var presentation = new Presentation(game, null, log);
        for (var i = 0; i < 3; i++)
        {
            world.Step(InputFrame.Neutral(TestGame.Layout));
            presentation.AfterTick(world);
        }
        var lines = log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("entity.lamp", lines[0]);
        Assert.Contains("entity.crate", lines[1]);
    }

    [Fact]
    public void AnEmitterTheGameStopsTellingOfSpawnsInFullAgain()
    {
        using var world = TestGame.NewWorld(1);
        var game = new Showing(TestGame.Game, (shown, show) =>
        {
            show.Emitter("entity.steam", new EmitterChange { Share = 7f });
            if (shown.Tick % 2 == 0)
                show.Emitter("entity.spout", new EmitterChange { Share = 0f });
        });
        var presentation = new Presentation(game, null, TextWriter.Null);
        Assert.Equal(1f, presentation.EmitterShare("entity.spout"));
        for (var i = 0; i < 4; i++)
        {
            world.Step(InputFrame.Neutral(TestGame.Layout));
            presentation.AfterTick(world);
            Assert.Equal(world.Tick % 2 == 0 ? 0f : 1f, presentation.EmitterShare("entity.spout"));
            Assert.Equal(1f, presentation.EmitterShare("entity.steam"));
        }
        // Without a tick it is set as well: that is how a new picture learns of it.
        presentation.Refresh(world);
        Assert.Equal(0f, presentation.EmitterShare("entity.spout"));
    }

    [Fact]
    public void AnEmitterShareThatIsNoNumberIsAnError()
    {
        using var world = TestGame.NewWorld(1);
        var presentation = new Presentation(new Showing(TestGame.Game, (_, show) => show.Emitter("entity.spout", new EmitterChange { Share = float.NaN })), null, TextWriter.Null);
        Assert.Throws<ArgumentException>(() => presentation.Refresh(world));
    }

    [Fact]
    public void ShowingAWorldDoesNotChangeIt()
    {
        using var rig = new Rig();
        using var silent = CreatureScenes.NewWorld("lizard_flat");
        using var shown = CreatureScenes.NewWorld("lizard_flat");
        var game = new Showing(TestGame.Game, (world, show) =>
        {
            show.Event(Chirp, world.Field.Creatures[0].Center, 1f, 1);
            show.Light("entity.lamp", new LightChange { Brightness = 0.5f });
        });
        var presentation = new Presentation(game, null, TextWriter.Null) { Audio = rig.System };
        var input = InputFrame.Neutral(TestGame.Layout);
        for (var i = 0; i < 240; i++)
        {
            silent.Step(input);
            shown.Step(input);
            presentation.AfterTick(shown);
            if (i % 50 == 0)
                presentation.Refresh(shown);
        }
        // The game's event every tick, and the footsteps the engine adds by itself.
        Assert.True(presentation.EventCount > 240);
        Assert.Equal(silent.ComputeHash(), shown.ComputeHash());
    }

    [Fact]
    public void ASteadyTickAllocatesNothing()
    {
        using var rig = new Rig();
        using var world = CreatureScenes.NewWorld("lizard_flat");
        var game = new Showing(TestGame.Game, (shown, show) =>
        {
            show.Event(Chirp, shown.Field.Creatures[0].Center, 0.5f, 1);
            show.Event(Hum, Vector3.Zero);
            show.Light("entity.lamp", new LightChange { Brightness = 0.5f });
            show.Object("entity.crate", Vector3.One, Quaternion.Identity);
            show.Emitter("entity.spout", new EmitterChange { Share = shown.Tick % 3 == 0 ? 0f : 0.5f });
            show.Source("entity.lizard", new SourceChange { On = shown.Tick % 20 < 10, Volume = 0.5f });
            if (shown.Tick % 7 != 0)
                show.Sound(Hum, 1, shown.Field.Creatures[0].Center, 0.5f);
            show.Music("test.danger", 0.5f);
        });
        rig.System.SetScene(new AudioScene([], [], [new SoundSource("lizard", "lamp_buzz", default) { Moves = true, IsOnCreature = true }]), null);
        var presentation = new Presentation(game, null, TextWriter.Null) { Audio = rig.System };
        var input = InputFrame.Neutral(TestGame.Layout);
        long Run(int ticks)
        {
            var bytes = 0L;
            for (var i = 0; i < ticks; i++)
            {
                world.Step(input);
                rig.System.Update(world.Field.Creatures[0].Center, -Vector3.UnitZ, Vector3.UnitY, 1f / 60f);
                var before = GC.GetAllocatedBytesForCurrentThread();
                presentation.AfterTick(world);
                presentation.Frame(world, 0.5f);
                bytes += GC.GetAllocatedBytesForCurrentThread() - before;
            }
            return bytes;
        }
        Run(30);
        var footsteps = presentation.EventCount;
        // The lowest of three rounds: a garbage collection of tests running in parallel counts once against this thread.
        var lowest = Math.Min(Run(120), Math.Min(Run(120), Run(120)));
        Assert.True(presentation.EventCount - footsteps > 3 * 120 * 2, "no footsteps among the events");
        Assert.Equal(0, lowest);
    }

    private static readonly string Steady = OfflineAudio.Sound("gen:sine 480 1", "loop = 1", "distance_max = 20");

    private static AudioMix Lasting => Mix with { Events = new Dictionary<string, string> { [Hum] = "hum", [Chirp] = "footstep" } };

    /// <summary>A source on a creature is heard where that is, without a word from the game.</summary>
    [MiniaudioFact]
    public void ASourceOnACreatureGoesAlong()
    {
        using var audio = new OfflineAudio(("hum", Steady));
        using var world = CreatureScenes.NewWorld("lizard_flat");
        audio.System.SetScene(new AudioScene([], [], [new SoundSource("lizard", "hum", new Vector3(500f, 0f, 0f)) { Moves = true, IsOnCreature = true }]), null);
        var presentation = new Presentation(new Showing(TestGame.Game, (_, _) => { }), null, TextWriter.Null) { Audio = audio.System };
        var start = world.Field.Creatures[0].Center;
        // The listener stands where it set out from, looking across its way.
        audio.Listener = start;
        var mix = new List<float>();
        for (var i = 0; i < 180; i++)
        {
            world.Step(InputFrame.Neutral(TestGame.Layout));
            presentation.AfterTick(world);
            mix.AddRange(audio.Frame());
        }
        var way = world.Field.Creatures[0].Center - start;
        Assert.True(way.X > 1f, $"it walked {way}");
        float[] heard = [.. mix];
        Assert.True(OfflineAudio.Rms(heard, 1, 2.5f, 3f) > 2f * OfflineAudio.Rms(heard, 0, 2.5f, 3f), "it is not heard from the right");
        // Its creature is gone, and so is the sound.
        world.Field.Remove(world.Field.HandleAt(0));
        presentation.Refresh(world);
        audio.Run(0.3f);
        Assert.Equal(0, audio.System.ActiveVoices);
    }

    [MiniaudioFact]
    public void ASoundLastsAsLongAsItIsToldOf()
    {
        using var audio = new OfflineAudio(("hum", Steady), ("footstep", Thud));
        audio.System.SetMix(Lasting);
        using var world = TestGame.NewWorld(1);
        var log = new StringWriter();
        var game = new Showing(TestGame.Game, (shown, show) =>
        {
            show.Sound(Lost, 0, Vector3.UnitX);
            show.Sound(Chirp, 0, Vector3.UnitX);
            if (shown.Tick is < 60 or >= 90)
                show.Sound(Hum, 1, new Vector3(1f, 0f, 0f), shown.Tick < 30 ? 1f : 0.5f);
        });
        var presentation = new Presentation(game, null, log) { Audio = audio.System };
        var mix = new List<float>();
        for (var i = 0; i < 120; i++)
        {
            world.Step(InputFrame.Neutral(TestGame.Layout));
            presentation.AfterTick(world);
            presentation.Refresh(world);
            mix.AddRange(audio.Frame());
        }
        float[] heard = [.. mix];
        var full = OfflineAudio.Rms(heard, 1, 0.25f, 0.45f);
        Assert.True(full > 0.1f);
        Assert.Equal(0.5f, OfflineAudio.Rms(heard, 1, 0.7f, 0.95f) / full, 0.02f);
        Assert.Equal(0f, OfflineAudio.Rms(heard, 1, 1.2f, 1.45f));
        Assert.Equal(0.5f, OfflineAudio.Rms(heard, 1, 1.7f, 1.95f) / full, 0.02f);
        Assert.Equal(2, audio.System.Started);
        // Said once each: what has no sound, and what has one that cannot last.
        Assert.Single(log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries), line => line.Contains($"audio.event.{Lost}"));
        Assert.Single(audio.Log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries), line => line.Contains("is no loop"));
        // The world goes, the audio stays: silence, and nothing asks the world any more.
        presentation.Audio = null;
        audio.Run(0.2f);
        Assert.Equal(0, audio.System.ActiveVoices);
        Assert.Null(audio.System.Walls);
    }

    [MiniaudioFact]
    public void ASourceTheGameStopsTellingOfIsAsItsTextAgain()
    {
        using var audio = new OfflineAudio(("hum", Steady));
        audio.System.SetScene(new AudioScene([], [], [new SoundSource("fan", "hum", Vector3.UnitX)]), null);
        using var world = TestGame.NewWorld(1);
        var presentation = new Presentation(new Showing(TestGame.Game, (shown, show) =>
        {
            if (shown.Tick <= 30)
                show.Source("entity.fan", new SourceChange { On = false });
        }), null, TextWriter.Null) { Audio = audio.System };
        for (var i = 0; i < 60; i++)
        {
            world.Step(InputFrame.Neutral(TestGame.Layout));
            presentation.AfterTick(world);
            audio.Frame();
            if (i == 20)
                Assert.Equal(0, audio.System.ActiveVoices);
        }
        Assert.Equal(1, audio.System.ActiveVoices);
    }

    /// <summary>The solids of the world muffle, the same replay gives the same samples, and the world is none the wiser.</summary>
    [MiniaudioFact]
    public void LastingSoundsFollowFromTheReplay()
    {
        var (first, hash) = Listen();
        var (second, _) = Listen();
        Assert.Equal(first, second);
        using var silent = CreatureScenes.NewWorld("lizard_wall");
        for (var i = 0; i < 240; i++)
            silent.Step(InputFrame.Neutral(TestGame.Layout));
        Assert.Equal(silent.ComputeHash(), hash);

        static (float[] Mix, ulong Hash) Listen()
        {
            using var audio = new OfflineAudio(("hum", Steady), ("footstep", Thud));
            audio.System.SetMix(Lasting with { Occlusion = new OcclusionSettings(900f, 0.45f, 0.15f) });
            audio.System.SetScene(new AudioScene([], [], [new SoundSource("lizard", "hum", default) { Moves = true, IsOnCreature = true }]), null);
            using var world = CreatureScenes.NewWorld("lizard_wall");
            var presentation = new Presentation(new Showing(TestGame.Game, (shown, show) => show.Sound(Hum, 0, shown.Field.Creatures[0].Center + Vector3.UnitZ, 0.5f)), null, TextWriter.Null) { Audio = audio.System };
            var mix = new List<float>();
            for (var i = 0; i < 240; i++)
            {
                world.Step(InputFrame.Neutral(TestGame.Layout));
                presentation.AfterTick(world);
                audio.Listener = new Vector3(0f, 1f, 6f);
                mix.AddRange(audio.Frame());
            }
            Assert.NotNull(audio.System.Walls);
            return ([.. mix], world.ComputeHash());
        }
    }
}
