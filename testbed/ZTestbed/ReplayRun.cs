using System.Globalization;
using System.Text;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Runtime;
using ZEngine.Simulation;

namespace ZTestbed;

/// <summary>
/// --replay: re-runs a replay headless, prints the end state summary and checks it against the recorded end hash. With
/// --trace it also writes one line per tick: tick, state hash and the state keys under the given prefixes, so two runs
/// can be diffed to find the first tick (and key) where they part.
/// </summary>
internal static class ReplayRun
{
    public static int Run(Options options, string? root, IGame game)
    {
        var path = ContentPaths.Resolve(options.Replay!, root);
        if (path == null)
        {
            Console.Error.WriteLine($"error: replay file not found: {options.Replay}");
            return ExitCodes.ArgumentError;
        }
        try
        {
            var replay = Replay.Parse(game, File.ReadAllText(path));
            using var stream = OpenWorld(replay, options, root, game);
            using var world = replay.CreateStartWorld(game);
            stream?.Attach(world, game);
            if (replay.StartState == null)
                ContentPaths.LoadRates(world, root, game);
            var start = $"seed {replay.Seed}";
            if (replay.StartState != null)
                start = $"inline state at tick {world.Tick}";
            RunTicks(replay, world, options);
            var hash = world.ComputeHash();
            var player = "";
            if (game.Player(world) is { } position)
                player = string.Create(CultureInfo.InvariantCulture, $", player at ({position.X:F3}, {position.Y:F3}, {position.Z:F3})");
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"replay: {game.Name}, {replay.Inputs.Length} tick(s) at {replay.TickRate} Hz, start {start}, end tick {world.Tick}, hash 0x{hash:X16}{player}"));
            var summary = game.Describe(world);
            if (summary.Length > 0)
                Console.WriteLine($"replay: {summary}");
            if (options.Out != null)
            {
                Directory.CreateDirectory(options.Out);
                var statePath = Path.GetFullPath(Path.Combine(options.Out, "end.state"));
                File.WriteAllText(statePath, world.ExportState());
                Console.WriteLine($"replay: end state -> {statePath}");
            }
            if (stream != null)
                Console.WriteLine(stream.Summary());
            if (replay.EndHash is not { } recorded)
            {
                Console.WriteLine("replay: no end_hash recorded");
                return ExitCodes.Success;
            }
            if (recorded == hash)
            {
                Console.WriteLine("replay: end hash matches");
                return ExitCodes.Success;
            }
            Console.Error.WriteLine($"error: end hash mismatch: recorded 0x{recorded:X16}, got 0x{hash:X16}");
            return ExitCodes.RuntimeError;
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return ExitCodes.RuntimeError;
        }
    }

    // Compares the scene with the one recorded, and opens it when it is a streamed world.
    private static StreamSession? OpenWorld(Replay replay, Options options, string? root, IGame game)
    {
        if (replay.Scene is not { } recorded)
            return null;
        if (ContentPaths.Resolve(recorded.Path, root) is not { } path)
        {
            if (WorldFile.IsWorld(recorded.Path))
                throw new FileNotFoundException($"the replay runs in {recorded.Path}, which does not exist here");
            Console.WriteLine($"replay: warning: its scene {recorded.Path} does not exist here; the replay may not reproduce (回放可能不再复现)");
            return null;
        }
        var host = new SceneHost(game, root, TestContent.Folders);
        var stream = WorldFile.IsWorld(path) ? StreamSession.Open(path, host, root, false, options.LoadSlowdown, null) : null;
        var current = host.Stamp(recorded.Path, stream?.Content.Scene ?? host.Load(path), stream?.Content.File);
        if (current.Hash != recorded.Hash)
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"replay: warning: {recorded.Path} changed since the recording (0x{recorded.Hash:X16}, now 0x{current.Hash:X16}); the replay may not reproduce (回放可能不再复现)"));
        return stream;
    }

    private static void RunTicks(Replay replay, World world, Options options)
    {
        if (options.Trace == null)
        {
            foreach (var input in replay.Inputs)
                world.Step(input);
            return;
        }
        TextWriter writer = Console.Out;
        string? tracePath = null;
        if (options.Out != null)
        {
            Directory.CreateDirectory(options.Out);
            tracePath = Path.GetFullPath(Path.Combine(options.Out, "trace.txt"));
            writer = new StreamWriter(tracePath);
        }
        try
        {
            WriteTrace(writer, world, options.Trace);
            foreach (var input in replay.Inputs)
            {
                world.Step(input);
                WriteTrace(writer, world, options.Trace);
            }
        }
        finally
        {
            if (tracePath != null)
                writer.Dispose();
        }
        if (tracePath != null)
            Console.WriteLine($"replay: trace -> {tracePath}");
    }

    // One line per tick: "tick N hash 0x... key=value ..." for the state keys under the prefixes, in state order.
    private static void WriteTrace(TextWriter writer, World world, string[] prefixes)
    {
        var state = world.ExportState();
        var line = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"tick {world.Tick} hash 0x{Fnv1a64.Hash(state):X16}"));
        foreach (var raw in state.Split('\n'))
        {
            var separator = raw.IndexOf(" = ", StringComparison.Ordinal);
            if (separator <= 0)
                continue;
            var key = raw[..separator];
            if (!prefixes.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal)))
                continue;
            line.Append(' ').Append(key).Append('=').Append(raw[(separator + 3)..].TrimEnd('\r'));
        }
        writer.WriteLine(line);
    }
}
