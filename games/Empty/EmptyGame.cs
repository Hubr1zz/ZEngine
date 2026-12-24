using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

namespace ZEngine.Games.Empty;

/// <summary>
/// A game without content of its own, for building scenes in the editor: creatures placed in a scene are steered by the
/// player (<see cref="PlayerComponent"/>) or walk about by themselves (<see cref="WanderComponent"/>), see
/// <see cref="EmptyBrain"/>. Without creatures its worlds only count ticks, keep their generator and hold what the host adds
/// from the engine (a streamed world). <see cref="NoteComponent"/> is the example for editor extensions.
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
    }

    public string Name => "empty";

    public InputLayout Input => EmptyActions.Layout;

    public WorldModuleRegistry Modules { get; }

    public ImmutableArray<InputAction> Controls => EmptyControls.All;

    public string InputMap => AssetFolder + "/input.params";

    public string AssetRoot => AssetFolder;

    public IReadOnlyDictionary<string, string> Scenes => _scenes;

    public void RegisterComponents(ComponentRegistry registry) => EmptyComponents.Register(registry);

    public World CreateWorld(ulong seed, int tickRate) => new(seed, tickRate, Input);

    /// <summary>The modules <see cref="CreatureField"/> and <see cref="EmptyBrain"/>, in that step order; none for a scene without creatures.</summary>
    public World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load) => CreateSceneWorld(scene, null, seed, tickRate, load);

    /// <summary>The same; with nodes for the abstract form in the scene (<see cref="OffscreenSetup"/>) creatures far from the player give up their bodies.</summary>
    public World CreateSceneWorld(ComposedScene scene, WorldFile? file, ulong seed, int tickRate, Func<string, ParamFile> load)
    {
        var world = CreateWorld(seed, tickRate);
        var creatures = CreatureSetup.Creatures(scene);
        if (creatures.IsEmpty)
            return world;
        try
        {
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
