using ZEngine.Animation;
using ZEngine.Audio;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>Scene text for tests: the engine's component types, scenes from strings and the committed scene files.</summary>
internal static class TestScenes
{
    public static ComponentRegistry Registry { get; } = CreateRegistry();

    private static ComponentRegistry CreateRegistry()
    {
        var registry = new ComponentRegistry();
        CoreComponents.Register(registry);
        RenderComponents.Register(registry);
        AudioComponents.Register(registry);
        SimulationComponents.Register(registry);
        AnimationComponents.Register(registry);
        return registry;
    }

    public static PrefabLibrary Prefabs() => PrefabLibrary.Scan(Registry, Path.Combine(TestRepo.Root, "testbed", "assets"));

    public static ComposedScene Compose(string text, string path = "test.scene") => ComposedScene.Compose([SceneFile.Parse(text, path, Registry)], new PrefabLibrary(Registry));

    /// <summary>Render scene of a committed <c>.scene</c> file (repository-relative).</summary>
    public static Scene Load(string path) => SceneLoader.Load(ComposedScene.Load(Path.Combine(TestRepo.Root, path), Prefabs()), TestRepo.Root, TextWriter.Null);

    /// <summary>An otherwise empty render scene whose <see cref="Scene.Source"/> is <paramref name="text"/>.</summary>
    public static Scene Empty(string text) => new("test") { Source = Compose(text), AssetRoot = TestRepo.Root };

    /// <summary>
    /// Scene text with lines changed: a line of <paramref name="extra"/> replaces the line of the same key or is added; one
    /// starting with <c>-</c> removes every line that starts with the rest of it.
    /// </summary>
    public static string Edit(string text, string extra)
    {
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        foreach (var line in extra.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line[0] == '-')
            {
                lines.RemoveAll(existing => existing.StartsWith(line[1..], StringComparison.Ordinal));
                continue;
            }
            var key = line[..(line.IndexOf(" = ", StringComparison.Ordinal) + 3)];
            lines.RemoveAll(existing => existing.StartsWith(key, StringComparison.Ordinal));
            lines.Add(line);
        }
        return string.Join("\n", lines) + "\n";
    }
}
