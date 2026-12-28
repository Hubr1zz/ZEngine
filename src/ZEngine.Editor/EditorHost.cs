using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core.Scenes;
using ZEngine.Platform;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Editor;

/// <summary>What the program around the editor supplies: the game, its folders and its worlds. The editor itself knows no game.</summary>
public interface IEditorHost
{
    /// <summary>Component types of the engine and the game.</summary>
    ComponentRegistry Registry { get; }

    /// <summary>The project folder; asset paths in components are relative to it.</summary>
    string AssetRoot { get; }

    /// <summary>Folders with the project's assets, scenes and prefabs.</summary>
    IReadOnlyList<string> AssetFolders { get; }

    /// <summary>The game's own asset folder: new scenes go to <c>scenes/</c>, new prefabs to <c>prefabs/</c> below it.</summary>
    string ContentFolder { get; }

    /// <summary>Folder for what belongs to this computer only (panel layout, last scene); not in the repository.</summary>
    string LocalFolder { get; }

    /// <summary>Whether a scene uses the parameter file the editor runs with now; otherwise the host has to start it again.</summary>
    bool HasSameParams(string scenePath);

    /// <summary>Plays the scene's sound; null when the program has none.</summary>
    AudioSystem? Audio { get; }

    /// <summary>A short knock that is heard where the person puts the listener.</summary>
    string TestSound { get; }

    /// <summary>Registers the extensions of every module; called again after a code hot reload.</summary>
    void RegisterExtensions(EditorExtensions extensions);

    /// <summary>Starts the game in the scene as it is now; throws <see cref="FormatException"/> when the game cannot run it.</summary>
    /// <param name="world">The world the scene is made from, as it is now; null for a single scene.</param>
    IPlaySession StartPlay(ComposedScene scene, WorldFile? world);
}

/// <summary>The viewport's picture in the window, in pixels: the game's menus are laid out in it and its mouse is counted from <see cref="Origin"/>.</summary>
public readonly record struct PlayPicture(Vector2 Origin, Vector2 Size);

/// <summary>A running game inside the editor.</summary>
public interface IPlaySession : IDisposable
{
    bool Paused { get; set; }

    long Tick { get; }

    /// <summary>The running simulation. The editor shows it to extensions only through <see cref="PlayView"/>.</summary>
    World World { get; }

    /// <summary>The game that runs it.</summary>
    IGame Game { get; }

    /// <summary>Adds what only exists in the game (creatures, the player's marker) to the drawn scene; again after every edit.</summary>
    void AddTo(Scene drawn);

    /// <summary>
    /// The scene to draw a streamed world with, the game's things in it: one of its own, because what is drawn comes and goes
    /// with the camera. A single scene is a world of its one region (<paramref name="world"/> null). Null for a scene that is
    /// loaded whole (one with what cannot be in a world yet), which is drawn as it is edited (<see cref="AddTo"/>). Called at
    /// the start and after every edit; throws when the edited world cannot be shown, which keeps the old picture.
    /// </summary>
    Scene? OpenStreamed(ComposedScene scene, WorldFile? world);

    /// <summary>The game's own menus, drawn over its picture in the viewport; null when it has none.</summary>
    IFrameUi? GameUi { get; }

    /// <summary>The game's menu asked to leave the game: true once, and the editor stops it as F5 does.</summary>
    bool TakeEndRequest();

    /// <summary>Runs the ticks this frame covers. <paramref name="camera"/> is the view the player sees, <paramref name="picture"/> where it is shown.</summary>
    void Update(Input input, CameraPose camera, PlayPicture picture, double deltaSeconds);

    /// <summary>Runs one tick while paused.</summary>
    void Step();

    /// <summary>Puts the moving things where they are now.</summary>
    void Apply(Renderer renderer);

    /// <summary>The camera to draw with: the game's own, or <paramref name="fly"/>.</summary>
    CameraPose View(CameraPose fly, double deltaSeconds);
}
