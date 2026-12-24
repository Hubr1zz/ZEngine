using System.Numerics;
using ZEngine.Core;
using ZEngine.Platform;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>
/// The player's input of a window run: the game's input map file (<see cref="IGame.InputMap"/>, hot reloaded; a broken edit
/// keeps the previous map) applied to keyboard, mouse and gamepad, offered to <see cref="IGame.SampleInput"/>.
/// </summary>
public sealed class PlayerInput : IInputSource
{
    private readonly IGame _game;
    private readonly string _file = "";
    private readonly ParamWatcher? _watcher;
    private int _errorVersion;

    /// <summary>Loads the game's map; throws <see cref="FormatException"/> naming file and line when it is malformed.</summary>
    public PlayerInput(IGame game, string? root)
    {
        _game = game;
        Actions = new ActionInput(ZEngine.Platform.InputMap.Empty(game.Controls).WithMenuDefaults());
        if (game.InputMap == null)
            return;
        _file = game.InputMap;
        if (root == null)
        {
            Console.Error.WriteLine($"warning: content root not located; {_file} not loaded, keyboard and gamepad do not control the game");
            return;
        }
        _watcher = new ParamWatcher(Path.Combine(root, _file), Console.Out);
        Actions.Map = Parse();
        foreach (var id in Actions.Map.UnboundActions)
            Console.WriteLine($"input map: {_file}: nothing is bound to {id}");
    }

    public ActionInput Actions { get; }

    /// <summary>Told after a reload of the map file: its path and the error, or null when the new map is in use.</summary>
    public Action<string, string?>? Reloaded { get; set; }

    public float ViewYaw { get; set; }

    public bool Button(string id) => Actions.IsDownOrTapped(id);

    public float Axis(string id) => Actions.Axis(id);

    public Vector2 Axis2D(string id) => Actions.Axis2D(id);

    /// <summary>Picks up an edited map file and samples this frame's actions.</summary>
    public void Update(Input input, double seconds)
    {
        Poll();
        Actions.Update(input, seconds);
    }

    private void Poll()
    {
        if (_watcher == null)
            return;
        if (_watcher.Poll())
        {
            try
            {
                Actions.Map = Parse();
                Reloaded?.Invoke(_watcher.Path, null);
            }
            catch (FormatException e)
            {
                Console.Error.WriteLine($"input map error: {e.Message} (keeping the previous map)");
                Reloaded?.Invoke(_watcher.Path, e.Message);
            }
        }
        if (_watcher.ErrorVersion == _errorVersion)
            return;
        _errorVersion = _watcher.ErrorVersion;
        Reloaded?.Invoke(_watcher.Path, _watcher.LastError);
    }

    private InputMap Parse() => ZEngine.Platform.InputMap.Parse(_file, _watcher!.Current, _game.Controls).WithMenuDefaults();
}
