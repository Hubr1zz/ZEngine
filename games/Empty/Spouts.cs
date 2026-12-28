using Roslyn.Utilities;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Games.Empty;

/// <summary>
/// The particle emitter of the same entity, and its <c>sound_source</c> if it has one, goes in bursts: on for a while, off for a while, starting on. The example of a
/// game switching an emitter (<see cref="EmptySpouts"/>).
/// </summary>
[Component("spout", Hint = "间歇喷发：同一个实体上的粒子发射器（和 sound_source）开一阵、关一阵")]
public record struct SpoutComponent()
{
    [Field("on_seconds", Unit = "s", Min = 0.1, Max = 600, Hint = "每次开多久")]
    public float OnSeconds = 4f;

    [Field("off_seconds", Unit = "s", Min = 0.1, Max = 600, Hint = "每次关多久")]
    public float OffSeconds = 6f;
}

/// <summary>
/// The emitters of a world of the empty game that go on and off (<see cref="SpoutComponent"/>), as world module
/// <see cref="ModuleId"/>. Its state is which entities and how long; whether one is on follows from the world's tick, and
/// <see cref="Present"/> tells it (<see cref="IPresentation.Emitter"/>, <see cref="IPresentation.Source"/>). The simulation itself does nothing with it.
/// </summary>
[State]
public sealed partial class EmptySpouts : IWorldModule
{
    [Id("empty.spouts")] public const string ModuleId = "empty.spouts";

    [State]
    private partial struct Spout
    {
        [StateField("entity")] public string Entity;
        [StateField("on_ticks")] public int OnTicks;
        [StateField("off_ticks")] public int OffTicks;

        /// <summary>Its entity has a <c>sound_source</c> as well, which goes with it.</summary>
        [StateField("sounds")] public bool Sounds;
    }

    [StateField("empty.spout")] private Spout[] _spouts = [];

    public string Id => ModuleId;

    /// <summary>Adds the module to <paramref name="world"/> when <paramref name="scene"/> has spouts.</summary>
    public static void AddTo(World world, ComposedScene scene)
    {
        var spouts = new List<Spout>();
        foreach (var (entity, spout) in scene.Each<SpoutComponent>())
            spouts.Add(new Spout { Entity = entity.Id, OnTicks = Ticks(spout.OnSeconds, world), OffTicks = Ticks(spout.OffSeconds, world), Sounds = entity.Source.Has("sound_source") });
        if (spouts.Count > 0)
            world.AddModule(new EmptySpouts { _spouts = [.. spouts] });
    }

    private static int Ticks(float seconds, World world) => Math.Max(1, (int)MathF.Round(seconds * world.TickRate));

    /// <summary>Whether spout <paramref name="index"/> (in the order of the scene) spawns at the world's tick.</summary>
    public bool IsOn(World world, int index) => world.Tick % (_spouts[index].OnTicks + _spouts[index].OffTicks) < _spouts[index].OnTicks;

    public int Count => _spouts.Length;

    public void Step(World world, InputFrame input)
    {
    }

    /// <summary>Tells which emitters, and the sounds with them, are off right now; one that is on is as its text says, which needs no telling.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Present(World world, IPresentation show)
    {
        for (var i = 0; i < _spouts.Length; i++)
        {
            if (IsOn(world, i))
                continue;
            show.Emitter(_spouts[i].Entity, new EmitterChange { Share = 0f });
            if (_spouts[i].Sounds)
                show.Source(_spouts[i].Entity, new SourceChange { On = false });
        }
    }

    public void Write(ParamWriter writer) => WriteState(writer, "");

    public static EmptySpouts Read(ParamReader reader) => ReadState(reader, "");

    // What the generated reader cannot know: a cycle must have a length.
    partial void OnStateRead(ParamReader reader, string prefix)
    {
        for (var i = 0; i < _spouts.Length; i++)
        {
            if (_spouts[i].OnTicks < 1 || _spouts[i].OffTicks < 1)
                throw new FormatException($"state: empty.spout.{i}.on_ticks and off_ticks must be at least 1");
        }
    }
}
