using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Simulation;

/// <summary>A game without anything of its own: a <see cref="ZEngine.Runtime.SceneHost"/> made with it knows exactly the engine's components.</summary>
sealed class NoGame : IGame
{
    public string Name => "none";

    public InputLayout Input => throw new NotSupportedException();

    public WorldModuleRegistry Modules => throw new NotSupportedException();

    public string AssetRoot => "";

    public IReadOnlyDictionary<string, string> Scenes => throw new NotSupportedException();

    public World CreateWorld(ulong seed, int tickRate) => throw new NotSupportedException();

    public World CreateSceneWorld(ComposedScene scene, ulong seed, int tickRate, Func<string, ParamFile> load) => throw new NotSupportedException();

    public InputFrame SampleInput(IInputSource source) => throw new NotSupportedException();
}
