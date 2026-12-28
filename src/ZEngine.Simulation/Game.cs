using System.Collections.Immutable;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Simulation;

/// <summary>
/// A game on the engine: its input layout, how to read its modules from state text, how to build its worlds, and the
/// few hooks a host (the testbed) needs. Hosts name only this interface and engine types; the game's own types stay in
/// its project under <c>games/</c>.
/// </summary>
public interface IGame
{
    /// <summary>Short name, e.g. the value of the testbed's <c>--game</c>.</summary>
    string Name { get; }

    /// <summary>The input actions every world of this game accepts (one instance: frames compare layouts by reference).</summary>
    InputLayout Input { get; }

    /// <summary>Readers of every module its worlds can hold.</summary>
    WorldModuleRegistry Modules { get; }

    /// <summary>
    /// Folder of the game's assets (scenes, prefabs, <c>ui/</c>, <c>audio/</c>, its own <c>weather.params</c>), relative to the
    /// content root: the repository while developing, the folder of the exe in a published game.
    /// </summary>
    string AssetRoot { get; }

    /// <summary>
    /// Folders of content the game shares with others (a library of models), relative to the content root. Its scenes may
    /// name files in them besides its own <see cref="AssetRoot"/>; a published game carries the ones they name
    /// (<c>tools/publish-game.ps1</c>). A folder that is not there is skipped.
    /// </summary>
    IReadOnlyList<string> SharedContent => [];

    /// <summary>Scene name → repository-relative <c>.scene</c> file.</summary>
    IReadOnlyDictionary<string, string> Scenes { get; }

    /// <summary>The world a replay starts from when it starts from a seed.</summary>
    World CreateWorld(ulong seed, int tickRate);

    /// <summary>Adds the game's own component types (its generated <c>&lt;Game&gt;Components.Register</c>), so its scenes can use them.</summary>
    void RegisterComponents(ComponentRegistry registry)
    {
    }

    /// <summary>Builds the world of <paramref name="scene"/> (a file of <see cref="Scenes"/>, composed by the host); every file it names is read through <paramref name="load"/> (repository-relative paths).</summary>
    World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load);

    /// <summary>
    /// The same for a scene that may be a world: <paramref name="world"/> is its <c>.world</c> file, whose passages become
    /// nodes of the <see cref="OffscreenGraph"/> (<see cref="CreatureSetup.FromScene"/>). Hosts call this one.
    /// </summary>
    World CreateSceneWorld(ComposedScene scene, WorldFile? world, ulong seed, int tickRate, Func<string, ParamFile> load) => CreateSceneWorld(scene, seed, tickRate, load);

    /// <summary>
    /// Whether <paramref name="scene"/> has something of this game's that its world is built from although it has no
    /// creature (a component the game turns into a module): the host then plays it in <see cref="CreateSceneWorld(ComposedScene, WorldFile?, ulong, int, Func{string, ParamFile})"/>'s
    /// world instead of <see cref="CreateWorld"/>'s. Scenes with creatures always are.
    /// </summary>
    bool BuildsWorldFrom(ComposedScene scene) => false;

    /// <summary>
    /// The actions the player's devices drive, bound to keys, mouse and gamepad by <see cref="InputMap"/>. They may differ
    /// from <see cref="Input"/>: a camera-relative stick here can become world axes there (<see cref="SampleInput"/>).
    /// </summary>
    ImmutableArray<InputAction> Controls => [];

    /// <summary>Repository-relative input map file binding <see cref="Controls"/> and the menu actions, or null when the game takes no player input.</summary>
    string? InputMap => null;

    /// <summary>
    /// The 2D action of <see cref="Controls"/> that turns the third-person camera of a play session (docs/第三人称相机.md),
    /// usually bound to the right stick; null when the game has none (dragging with the right mouse button turns the camera
    /// either way). The host reads it; it is no input of the simulation unless <see cref="SampleInput"/> makes it one.
    /// </summary>
    string? LookControl => null;

    /// <summary>This tick's input from the mapped <see cref="Controls"/>; physical keys and buttons are not visible here.</summary>
    InputFrame SampleInput(IInputSource source);

    /// <summary>One line about the world for host summaries, or empty.</summary>
    string Describe(World world) => "";

    /// <summary>Where the player is (marker, feedback entries), or null when the game has none.</summary>
    Vector3? Player(World world) => null;

    /// <summary>
    /// The point a streamed world loads around (<see cref="WorldStream"/>), usually the player; null keeps what is loaded.
    /// It decides simulation results: compute it from the world's state only, never from the camera.
    /// </summary>
    Vector3? Focus(World world) => Player(world);

    /// <summary>The creature the player steers, which hosts follow with the camera; null when nobody does (then the camera stays free). By default the first one of the scene while it is there.</summary>
    Handle? PlayerCreature(World world) => world.Get<CreatureField>() is { } field && field.IsAlive(Handle.First) ? Handle.First : null;

    /// <summary>
    /// How many creatures of each body plan, beyond those a scene starts with, a host makes ready to draw. Slots of creatures
    /// that went are drawn again by themselves; a game that lets the number grow says here by how much. Presentation only.
    /// </summary>
    int SpareCreatures => 0;

    /// <summary>A point the host may mark in debug views (for example a goal), or null.</summary>
    Vector3? Marker(World world) => null;

    /// <summary>
    /// The one way from the game to what people see and hear (docs/表现通道设计.md): asked after every tick, and again without a
    /// tick when the picture is new (then its events are dropped). Tell <paramref name="show"/> what happened in the tick
    /// (<see cref="IPresentation.Event"/>) and what is not as the scene text says right now (lamps, movable things, emitters). Output
    /// only: compute everything from the world's state, change nothing in it and leave its random numbers alone, so a replay
    /// shows and sounds the same and a headless run, which never asks, ends with the same hash. It runs every tick: allocate
    /// nothing (mark the implementation <c>[PerformanceSensitive]</c>, use constant ids).
    /// </summary>
    void Present(World world, IPresentation show)
    {
    }

    /// <summary>A file the game read through <c>load</c> changed (hot reload); returns true when the change was applied to <paramref name="world"/>.</summary>
    bool Reload(World world, string path, ParamFile file) => false;
}

/// <summary>
/// Takes what a game shows of a tick (<see cref="IGame.Present"/>, docs/表现通道设计.md). Two kinds: an event happened in the
/// tick that just ran and is gone with it; a level (lamp, movable thing, emitter) says how something is now, and one not told in
/// a call is as the scene text says again. Nothing can be read back.
/// </summary>
public interface IPresentation
{
    /// <summary>
    /// Something happened in the tick: the game only names it, the texts decide what it sounds like
    /// (<c>audio.event.&lt;id&gt; = &lt;sound&gt;</c> in <c>audio/mix.params</c>; an event without a sound is silent and reported once).
    /// Derive it from state that is true for exactly one tick, e.g. a counter of ticks since it happened being 0
    /// (<see cref="World.Tick"/> is already one further here than it was inside the modules' step).
    /// </summary>
    /// <param name="id">Declared with <c>[Id]</c>, e.g. <c>empty.creature.call</c>.</param>
    /// <param name="strength">0..1, times the volume of the sound.</param>
    /// <param name="source">Tells apart what makes the same event in one tick (index of the creature); with the tick it seeds the sound's random volume and pitch.</param>
    void Event(string id, Vector3 position, float strength = 1f, int source = 0);

    /// <summary>A lamp of a streamed world that is not as its scene text says: moved, dimmed, off.</summary>
    /// <param name="entity">Id of the entity with the light, e.g. <c>entity.hall_lamp</c>. A light that is not in the world is reported once and ignored.</param>
    void Light(string entity, in LightChange change);

    /// <summary>Where a movable thing of a streamed world is (an entity with <c>movable</c>).</summary>
    /// <param name="entity">Id of the entity, e.g. <c>entity.lift</c>. One that is not in the world or not movable is reported once and ignored.</param>
    /// <param name="isJump">It did not travel here since the last tick (respawn, cut).</param>
    void Object(string entity, Vector3 position, Quaternion rotation, bool isJump = false);

    /// <summary>A particle emitter of the scene that does not spawn as its text says: less, or not at all.</summary>
    /// <param name="entity">Id of the entity with the <c>emitter</c>, e.g. <c>entity.pipe_drip</c>. One the picture does not have is reported once and ignored.</param>
    void Emitter(string entity, in EmitterChange change);

    /// <summary>
    /// A sound source of the scene that is not as its text says: on, off, quieter. One on a creature or a movable thing goes
    /// along by itself, that needs no telling.
    /// </summary>
    /// <param name="entity">Id of the entity with the <c>sound_source</c>, e.g. <c>entity.pump_hum</c>. One the scene does not have is reported once and ignored.</param>
    void Source(string entity, in SourceChange change);

    /// <summary>
    /// A sound that goes on for as long as it is told of, without an entity in the scene (the breath of a creature that came
    /// while the game runs); not told of any more it fades out.
    /// </summary>
    /// <param name="id">Declared with <c>[Id]</c>; <c>audio.event.&lt;id&gt;</c> in <c>audio/mix.params</c> names its sound, which has to be a loop.</param>
    /// <param name="source">Tells apart what makes the same sound (index of the creature); the same number is the same sound going on.</param>
    /// <param name="volume">0..1, times the volume of the sound.</param>
    void Sound(string id, int source, Vector3 position, float volume = 1f);

    /// <summary>How strong a situation is right now (0..1; one not told of is 0). The layers of the region's music follow it (<c>audio/music/*.music</c>).</summary>
    /// <param name="situation">Declared with <c>[Id]</c>, e.g. <c>empty.danger</c>. One no layer listens to is reported once and ignored.</param>
    void Music(string situation, float level = 1f);
}

/// <summary>What the game has made of a sound source (<see cref="IPresentation.Source"/>).</summary>
public readonly record struct SourceChange()
{
    /// <summary>Whether it plays; null = as in the text.</summary>
    public bool? On { get; init; }

    /// <summary>0..1, times its volume in the text.</summary>
    public float Volume { get; init; } = 1f;
}

/// <summary>What the game has made of a particle emitter (<see cref="IPresentation.Emitter"/>).</summary>
public readonly record struct EmitterChange()
{
    /// <summary>
    /// 0..1: the share of the particles its rate schedules that are spawned; 0 = off. Those in the air live on to their end.
    /// A type all of whose emitters are off costs nothing once its last particles are gone.
    /// </summary>
    public float Share { get; init; } = 1f;
}

/// <summary>What the game has made of a lamp (<see cref="IPresentation.Light"/>).</summary>
public readonly record struct LightChange()
{
    /// <summary>Where it is; null = where the scene text puts it.</summary>
    public Vector3? Position { get; init; }

    /// <summary>Where it points; null = as in the text.</summary>
    public Vector3? Direction { get; init; }

    /// <summary>Times its intensity in the text; 0 = off.</summary>
    public float Brightness { get; init; } = 1f;
}

/// <summary>
/// The mapped state of <see cref="IGame.Controls"/>, by action id, sampled once per frame. All neutral while a menu holds
/// the input. Asking for an undeclared action or the wrong kind throws.
/// </summary>
public interface IInputSource
{
    /// <summary>Yaw in radians of the camera the player sees, for camera-relative movement. It changes only when the person turns the camera.</summary>
    float ViewYaw { get; }

    /// <summary>Whether the button is held, or was tapped since the last tick.</summary>
    bool Button(string id);

    /// <summary>Value in [-1, 1].</summary>
    float Axis(string id);

    /// <summary>Value inside the unit disc; x right, y up (forward).</summary>
    Vector2 Axis2D(string id);
}

public static class InputSourceExtensions
{
    /// <summary>2D action <paramref name="id"/> as movement on the ground relative to the view: the result's X is world X, its Y world Z.</summary>
    public static Vector2 GroundAxis2D(this IInputSource source, string id)
    {
        var value = source.Axis2D(id);
        var forward = MathUtil.ForwardFromYawPitch(source.ViewYaw, 0f);
        var right = Vector3.Cross(forward, Vector3.UnitY);
        var move = right * value.X + forward * value.Y;
        return new Vector2(move.X, move.Z);
    }
}

public static class GameExtensions
{
    /// <summary>Reads state text of one of <paramref name="game"/>'s worlds.</summary>
    public static World ImportState(this IGame game, string text) => World.ImportState(text, game.Input, game.Modules);
}
