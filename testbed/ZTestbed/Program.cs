using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using ZEngine.Games.Empty;
using ZEngine.Games.Proto;
using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Simulation;

namespace ZTestbed;

/// <summary>
/// The development and test shell on the runtime (<c>src/ZEngine.Runtime</c>): the command line of <see cref="Options"/>,
/// headless pictures, replays, the editor and the tools around a window run (<see cref="DevShell"/>). A game ships with
/// its own exe (<c>games/&lt;Game&gt;.App</c>), not with this. Exit codes: <see cref="ExitCodes"/>.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == IdCommand.Name)
            return IdCommand.Run(args[1..], ContentPaths.FindRoot());
        if (args.Length > 0 && args[0] == SceneCommand.Name)
            return SceneCommand.Run(args[1..], ContentPaths.FindRoot());
        if (args.Length > 0 && args[0] == AssetCommand.Name)
            return AssetCommand.Run(args[1..], ContentPaths.FindRoot());
        if (args.Length > 0 && args[0] == AudioDemo.Name)
            return AudioDemo.Run(args[1..], ContentPaths.FindRoot());
        var processStart = Process.GetCurrentProcess().StartTime.ToUniversalTime();
        if (!Options.TryParse(args, out var options, out var error))
        {
            Console.Error.WriteLine($"error: {error}");
            Console.Error.WriteLine(Options.Usage);
            return ExitCodes.ArgumentError;
        }
        // A UI script drives the window without showing it, like --hidden.
        var scripted = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(UiScript.EnvironmentVariable));
        RunWindow.Start(options, !options.Headless && (options.Hidden || scripted));
        if (!GameCatalog.TryCreate(options.Game, out var game))
        {
            Console.Error.WriteLine($"error: unknown game '{options.Game}' (available: {string.Join(", ", GameCatalog.Names)})");
            return ExitCodes.ArgumentError;
        }
        var root = ContentPaths.FindRoot();
        if (options.Replay != null)
            return ReplayRun.Run(options, root, game);
        var paramsPath = ResolveParams(options, root, out error);
        if (error.Length > 0)
        {
            Console.Error.WriteLine($"error: {error}");
            return ExitCodes.ArgumentError;
        }
        if (options.DeriveClosedPalette != null)
            return Tools.DeriveClosedPalette(options.DeriveClosedPalette, options.OutFile!, root);
#if DEBUG
        if (options.Edit)
            return Edit(options, game, root);
#endif
        var sceneName = options.ImportMaterials ?? options.Scene;
        if (!RunContent.TryResolveScene(game, sceneName, root, out var scenePath))
        {
            Console.Error.WriteLine($"error: scene file not found: {sceneName}");
            return ExitCodes.ArgumentError;
        }
        try
        {
            using var content = RunContent.Open(game, options, root, paramsPath, sceneName, scenePath, TestContent.Folders, !options.Headless);
            if (options.ImportMaterials != null)
                return Tools.ImportMaterials(content.Scene, options.OutFile!, content.Palettes.Open, root);
            content.Finish();
            var camera = content.ResolveCamera(options, out error);
            if (error.Length > 0)
            {
                Console.Error.WriteLine($"error: {error}");
                return ExitCodes.ArgumentError;
            }
            if (options.Headless && content.Creatures != null)
                return CreatureBurst.Run(options, content.Creatures, content.Scene, content.Stream, content.Settings, content.BakeDirectory(options));
            if (options.Headless)
                return HeadlessRun.Run(options, content.Scene, camera, content.Settings, content.LoadMs, processStart, content.BakeDirectory(options), game, root);
            return WindowRun.Run(options, content, camera, "ZTestbed", new DevShell(options));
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

#if DEBUG
    private static int Edit(Options options, IGame game, string? root)
    {
        try
        {
            return EditorRun.Run(options, game, root);
        }
        catch (Exception e) when (e is GpuUnavailableException or MeshPoolFullException or FormatException or FileNotFoundException or TimeoutException)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return ExitCodes.RuntimeError;
        }
    }
#endif

    /// <summary>--params if given (must exist), else the .params beside a .world, else the testbed's own (<see cref="TestContent.DefaultParams"/>).</summary>
    internal static string? ResolveParams(Options options, string? root, out string error) => RunContent.ResolveParams(options, root, TestContent.DefaultParams, out error);
}

/// <summary>
/// The one composition point that names games: <c>--game</c> name → game. Everything else in the testbed works through
/// <see cref="IGame"/> and engine types.
/// </summary>
internal static class GameCatalog
{
    public const string Default = "proto";

    private static readonly Dictionary<string, Func<IGame>> _games = new(StringComparer.Ordinal)
    {
        ["proto"] = () => new ProtoGame(),
        ["empty"] = () => new EmptyGame(),
    };

    public static IEnumerable<string> Names => _games.Keys;

#if DEBUG
    /// <summary>Editor extensions of the games that have some (<c>games/&lt;Game&gt;.Editor</c>).</summary>
    private static readonly Dictionary<string, Action<ZEngine.Editor.EditorExtensions>> _editors = new(StringComparer.Ordinal)
    {
        ["empty"] = ZEngine.Games.Empty.Editor.GeneratedExtensions.Register,
    };

    public static void RegisterEditor(string game, ZEngine.Editor.EditorExtensions extensions) => _editors.GetValueOrDefault(game)?.Invoke(extensions);
#endif

    public static bool TryCreate(string name, [NotNullWhen(true)] out IGame? game)
    {
        game = null;
        if (!_games.TryGetValue(name, out var create))
            return false;
        game = create();
        return true;
    }
}
