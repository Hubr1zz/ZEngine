using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>
/// The entry of a game's own exe: <c>return GameHost.Run(new MyGame(), args, startScene);</c>. Finds the content root
/// (<see cref="ContentPaths.FindRoot(IGame)"/>), reads the command line (<see cref="RunOptions.Usage"/>), loads the scene
/// and plays it in a window (<see cref="WindowRun"/>) with sound and the game's menu. Returns the exit code
/// (<see cref="ExitCodes"/>).
/// </summary>
public static class GameHost
{
    /// <param name="scene">The scene the game starts in unless the command line names another: a name of <see cref="IGame.Scenes"/>, or a <c>.scene</c> or <c>.world</c> file relative to the content root.</param>
    public static int Run(IGame game, string[] args, string scene)
    {
        var options = new RunOptions { Scene = scene, Play = true };
        if (!RunOptions.TryParse(args, options, out var error))
        {
            Console.Error.WriteLine($"error: {error}");
            Console.Error.WriteLine($"{game.Name} {RunOptions.Usage}");
            return ExitCodes.ArgumentError;
        }
        return Run(game, options);
    }

    /// <summary>Plays <paramref name="game"/> as <paramref name="options"/> say.</summary>
    public static int Run(IGame game, RunOptions options)
    {
        RunWindow.Start(options, options.Hidden);
        var root = ContentPaths.FindRoot(game);
        if (root == null)
            Console.Error.WriteLine($"warning: content root not located (no folder above the program holds {game.AssetRoot}); the game runs without its files");
        // A game's files are named from the content root, wherever the program was started from.
        options.Scene = InContent(options.Scene, root);
        if (options.Params != null)
            options.Params = InContent(options.Params, root);
        var paramsPath = RunContent.ResolveParams(options, root, null, out var error);
        if (error.Length > 0)
        {
            Console.Error.WriteLine($"error: {error}");
            return ExitCodes.ArgumentError;
        }
        if (!RunContent.TryResolveScene(game, options.Scene, root, out var scenePath))
        {
            Console.Error.WriteLine($"error: scene file not found: {options.Scene}");
            return ExitCodes.ArgumentError;
        }
        try
        {
            using var content = RunContent.Open(game, options, root, paramsPath, options.Scene, scenePath, null, realTime: true);
            content.Finish();
            var camera = content.ResolveCamera(options, out error);
            if (error.Length > 0)
            {
                Console.Error.WriteLine($"error: {error}");
                return ExitCodes.ArgumentError;
            }
            return WindowRun.Run(options, content, camera, game.Name);
        }
        catch (Exception e) when (e is GpuUnavailableException or MeshPoolFullException or FormatException or FileNotFoundException or TimeoutException)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return ExitCodes.RuntimeError;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"error: {e}");
            return ExitCodes.RuntimeError;
        }
    }

    private static string InContent(string path, string? root)
    {
        if (root == null || Path.IsPathRooted(path))
            return path;
        var inRoot = Path.Combine(root, path);
        return File.Exists(inRoot) ? Path.GetFullPath(inRoot) : path;
    }
}
