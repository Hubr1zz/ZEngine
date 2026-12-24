using ZEngine.Runtime;

namespace ZEngine.Games.Proto.App;

/// <summary>The game Proto as a program of its own: starts in its lizard field (<see cref="ProtoGame.Scenes"/>); the command line is <see cref="RunOptions.Usage"/>.</summary>
internal static class Program
{
    private static int Main(string[] args) => GameHost.Run(new ProtoGame(), args, "lizard");
}
