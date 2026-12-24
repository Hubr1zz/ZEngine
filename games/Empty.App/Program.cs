using ZEngine.Runtime;

namespace ZEngine.Games.Empty.App;

/// <summary>The game Empty as a program of its own: starts in its streamed world (<c>worlds/ecology</c>); the command line is <see cref="RunOptions.Usage"/>.</summary>
internal static class Program
{
    private static int Main(string[] args) => GameHost.Run(new EmptyGame(), args, EmptyGame.AssetFolder + "/worlds/ecology/ecology.world");
}
