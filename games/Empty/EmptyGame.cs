using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Roslyn.Utilities;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Games.Empty;

/// <summary>
/// A game without content of its own, for building scenes in the editor: creatures placed in a scene are steered by the
/// player (<see cref="PlayerComponent"/>) or walk about by themselves (<see cref="WanderComponent"/>), see
/// <see cref="EmptyBrain"/>. Without creatures its worlds only count ticks, keep their generator and hold what the host adds
/// from the engine (a streamed world). <see cref="NoteComponent"/> is the example for editor extensions. It is also the
/// first user of what a game shows of its world (<see cref="Present"/>, docs/表现通道设计.md), one small example each: a scene
/// with <see cref="RainCycleComponent"/> has rain that comes and goes, a wanderer calls when it sets off, an emitter with
/// <see cref="SpoutComponent"/> goes on and off.
/// </summary>
public sealed class EmptyGame : IGame
{
    public const string AssetFolder = "games/Empty/assets";

    /// <summary>The body of the creatures the editor places.</summary>
    public const string LizardPlan = AssetFolder + "/creatures/lizard.params";

    private static readonly Dictionary<string, string> _scenes = new(StringComparer.Ordinal);

    public EmptyGame()
    {
        Modules = new WorldModuleRegistry();
        Modules.RegisterEngineModules();
        Modules.Register(EmptyBrain.ModuleId, EmptyBrain.Read);
        Modules.Register(EmptyRain.ModuleId, (reader, _) => EmptyRain.Read(reader));
        Modules.Register(EmptySpouts.ModuleId, (reader, _) => EmptySpouts.Read(reader));
    }

    public string Name => "empty";

    public InputLayout Input => EmptyActions.Layout;

    public WorldModuleRegistry Modules { get; }

    public ImmutableArray<InputAction> Controls => EmptyControls.All;

    public string InputMap => AssetFolder + "/input.params";

    public string LookControl => EmptyControls.Look;

    public string AssetRoot => AssetFolder;

    /// <summary>
    /// <c>assets</c>: the decor library (<c>decor/</c> below it), which its worlds take dressing from instead of keeping
    /// copies. <c>testbed/assets</c>: the pond maps and the particle types of the test scenes, which the example scene
    /// <c>scenes/present</c> uses.
    /// </summary>
    public IReadOnlyList<string> SharedContent { get; } = ["assets", "testbed/assets"];

    public IReadOnlyDictionary<string, string> Scenes => _scenes;

    public void RegisterComponents(ComponentRegistry registry) => EmptyComponents.Register(registry);

    public World CreateWorld(ulong seed, int tickRate) => new(seed, tickRate, Input);

    /// <summary>
    /// The modules a scene asks for, in this step order: <see cref="EmptyRain"/> and the engine's <see cref="WeatherField"/>
    /// (<see cref="RainCycleComponent"/>), <see cref="EmptySpouts"/> (<see cref="SpoutComponent"/>), <see cref="CreatureField"/>
    /// and <see cref="EmptyBrain"/> (creatures); none for a scene with none of these.
    /// </summary>
    public World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load) => CreateSceneWorld(scene, null, seed, tickRate, load);

    /// <summary>A scene with weather or spouts gets its modules without a creature in it as well.</summary>
    public bool BuildsWorldFrom(ComposedScene scene) => scene.Each<RainCycleComponent>().Any() || scene.Each<SpoutComponent>().Any();

    /// <summary>The same; with nodes for the abstract form in the scene (<see cref="OffscreenSetup"/>) creatures far from the player give up their bodies.</summary>
    public World CreateSceneWorld(ComposedScene scene, WorldFile? file, ulong seed, int tickRate, Func<string, ParamFile> load)
    {
        var world = CreateWorld(seed, tickRate);
        try
        {
            EmptyRain.AddTo(world, scene);
            EmptySpouts.AddTo(world, scene);
            var creatures = CreatureSetup.Creatures(scene);
            if (creatures.IsEmpty)
                return world;
            var field = CreatureField.Create(CreatureSetup.FromScene(scene, load, file));
            world.AddModule(field);
            world.AddModule(EmptyBrain.Create(field, creatures));
            return world;
        }
        catch
        {
            world.Dispose();
            throw;
        }
    }

    /// <summary>World move axes from the camera-relative <see cref="EmptyControls.Move"/>.</summary>
    public InputFrame SampleInput(IInputSource source)
    {
        var move = source.GroundAxis2D(EmptyControls.Move);
        return InputFrame.Neutral(Input).WithAxis(EmptyActions.MoveX, move.X).WithAxis(EmptyActions.MoveZ, move.Y);
    }

    /// <summary>What a world of this game shows beyond its scene text: wanderers call and are a danger nearby, spouts are off for a while. The rain is not here: it is state (<see cref="EmptyRain"/>).</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Present(World world, IPresentation show)
    {
        world.Get<EmptyBrain>()?.Present(show);
        world.Get<EmptySpouts>()?.Present(world, show);
    }

    public string Describe(World world)
    {
        if (world.Get<CreatureField>() is not { } field)
            return "";
        var text = $"{field.Creatures.Length} creature(s)";
        if (field.Offscreen != null)
        {
            var bodies = Enumerable.Range(0, field.Creatures.Length).Count(field.IsEntity);
            var gone = Enumerable.Range(0, field.Creatures.Length).Count(i => field.FormOf(i) == CreatureForm.Gone);
            text += $" ({bodies} with a body, {field.Creatures.Length - bodies - gone} abstract, {gone} gone)";
        }
        if (Player(world) is not { } player)
            return text;
        return text + string.Create(CultureInfo.InvariantCulture, $"; player at ({player.X:F3}, {player.Y:F3}, {player.Z:F3})");
    }

    public Handle? PlayerCreature(World world) => world.Get<EmptyBrain>() is { Player.IsNone: false } brain ? brain.Player : null;

    public Vector3? Player(World world) => PlayerCreature(world) is { } player ? world.Get<CreatureField>()!.Creatures[player].Center : null;

    /// <summary>The player, else the first creature there is: one that walks alone needs a floor as well.</summary>
    public Vector3? Focus(World world)
    {
        if (Player(world) is { } player)
            return player;
        var field = world.Get<CreatureField>();
        for (var i = 0; i < field?.Creatures.Length; i++)
        {
            if (!field.HandleAt(i).IsNone)
                return field.PositionOf(i);
        }
        return null;
    }
}
