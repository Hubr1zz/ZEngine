using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Games.Proto;

/// <summary>
/// The prototype game: the placeholder point (S2) driven by <see cref="PlaceholderActions"/>, and creature scenes whose
/// creatures walk scripted and random goals or chase each other (<see cref="ProtoBrain"/>). Worlds started from a seed
/// hold the placeholder point and the engine's <see cref="WeatherField"/> and <see cref="DayField"/>; scene worlds hold <see cref="PlaceholderPoint"/>,
/// <see cref="CreatureField"/> and <see cref="ProtoBrain"/>, stepped in that order.
/// </summary>
public sealed class ProtoGame : IGame
{
    public const string AssetFolder = "games/Proto/assets";

    private static readonly Dictionary<string, string> _scenes = new(StringComparer.Ordinal)
    {
        ["lizard"] = AssetFolder + "/scenes/lizard_field.scene",
        ["creatures"] = AssetFolder + "/scenes/creatures_field.scene",
    };

    /// <summary>The placeholder actions plus those of the engine's weather and clock (<see cref="WeatherActions"/>, <see cref="DayActions"/>, the testbed's 天气 panel).</summary>
    public static InputLayout InputLayout { get; } = new([.. PlaceholderActions.Layout.Actions, new(WeatherActions.Rain, InputKind.Axis), new(DayActions.Hour, InputKind.Axis), new(DayActions.Hold, InputKind.Button)]);

    public ProtoGame()
    {
        Modules = new WorldModuleRegistry();
        Modules.Register(PlaceholderPoint.ModuleId, (reader, _) => PlaceholderPoint.Read(reader));
        Modules.RegisterEngineModules();
        Modules.Register(ProtoBrain.ModuleId, ProtoBrain.Read);
    }

    public string Name => "proto";

    public InputLayout Input => InputLayout;

    public WorldModuleRegistry Modules { get; }

    public ImmutableArray<InputAction> Controls => PlayerControls.All;

    public string InputMap => AssetFolder + "/input.params";

    public string LookControl => PlayerControls.Look;

    public string AssetRoot => AssetFolder;

    public IReadOnlyDictionary<string, string> Scenes => _scenes;

    public World CreateWorld(ulong seed, int tickRate)
    {
        var world = new World(seed, tickRate, InputLayout);
        world.AddModule(new PlaceholderPoint());
        world.AddModule(new WeatherField());
        world.AddModule(new DayField());
        return world;
    }

    public void RegisterComponents(ComponentRegistry registry) => ProtoComponents.Register(registry);

    public World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load) => ProtoSetup.FromScene(scene, load).CreateWorld(seed, tickRate);

    /// <summary>World move axes from the camera-relative <see cref="PlayerControls.Move"/>, and jump.</summary>
    public InputFrame SampleInput(IInputSource source)
    {
        var move = source.GroundAxis2D(PlayerControls.Move);
        return InputFrame.Neutral(Input).WithAxis(PlaceholderActions.MoveX, move.X).WithAxis(PlaceholderActions.MoveZ, move.Y).WithButton(PlaceholderActions.Jump, source.Button(PlaceholderActions.Jump));
    }

    /// <summary>Creature count, the first creature's plan, position and goals reached; empty for a world without creatures.</summary>
    public string Describe(World world)
    {
        var field = world.Get<CreatureField>();
        var brain = world.Get<ProtoBrain>();
        if (field == null || brain == null || field.Count == 0)
            return "";
        if (!field.TryGet(Handle.First, out var first))
            return $"{field.Count} creature(s)";
        var center = first.Center;
        return string.Create(CultureInfo.InvariantCulture, $"{field.Count} creature(s); creature 0 ({first.Plan.Name}) at ({center.X:F3}, {center.Y:F3}, {center.Z:F3}), goals reached {brain.Intents[0].GoalsReached}");
    }

    /// <summary>The first creature's middle in a creature world (null once it is gone), else the placeholder point.</summary>
    public Vector3? Player(World world)
    {
        var field = world.Get<CreatureField>();
        if (field == null || field.Creatures.Length == 0)
            return world.Get<PlaceholderPoint>()?.Position;
        return field.TryGet(Handle.First, out var first) ? first.Center : null;
    }

    /// <summary>The first creature's autopilot target.</summary>
    public Vector3? Marker(World world)
    {
        if (world.Get<ProtoBrain>() is not { } brain || world.Get<CreatureField>() is not { } field || !field.IsAlive(Handle.First))
            return null;
        return brain.Intents[0].Target;
    }

    /// <summary>
    /// A behavior file changed: it replaces the behavior of every plan named by its <c>behavior.body</c>. Returns false for
    /// any other file; throws <see cref="FormatException"/> (and keeps everything) when the behavior does not parse.
    /// </summary>
    public bool Reload(World world, string path, ParamFile file)
    {
        var field = world.Get<CreatureField>();
        var brain = world.Get<ProtoBrain>();
        var body = Behavior.BodyOf(file);
        if (field == null || brain == null || body == null)
            return false;
        var behavior = Behavior.FromFile(file, body);
        var applied = false;
        for (var i = 0; i < field.Plans.Count; i++)
        {
            if (field.Plans[i].Name != body)
                continue;
            brain.SetBehavior(i, behavior);
            applied = true;
        }
        return applied;
    }
}
