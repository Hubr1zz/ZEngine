using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.Streaming;

namespace ZEngine.Tests;

/// <summary>The text of a streamed world edited while it is shown (hot reload, docs/场景与世界合一.md 批 4): its lights shine as written now.</summary>
[Trait("Category", "Gpu")]
[Collection(GpuCollection.Name)]
public sealed class WorldRewriteTests(ITestOutputHelper output) : IDisposable
{
    private static readonly CameraPose InRoom = new(new Vector3(2f, 2.2f, -2.6f), -2f, -0.15f);
    private readonly StreamedView.World _world = new(output);

    public void Dispose() => _world.Dispose();

    private static float Lamp(StreamedView.View view, string name) => view.World.Scene.Lights.Where(light => light.Name == name).Sum(light => light.Intensity);

    private void Rewrite(StreamedView.View view, (string Name, string Text)[] rooms)
    {
        foreach (var (name, text) in rooms)
            File.WriteAllText(_world.Folder.PathOf(name + ".scene"), text);
        view.World.Rewrite(ComposedScene.Load(WorldFile.Load(_world.Folder.PathOf("test.world")), TestScenes.Prefabs()));
    }

    [Fact]
    public void TheLightsShineAsTheEditedTextSaysAndTheGameChangesThemOnTop()
    {
        var settings = StreamedView.Settings(false);
        using var view = _world.Open(settings, true, WorldProbeTests.Rooms());
        view.Draw(InRoom, settings);
        Assert.Equal((50f, 80f, 0f), (Lamp(view, "a_lamp"), Lamp(view, "c_lamp"), Lamp(view, "new_lamp")));

        // Brighter, gone, and one that was not there.
        var edited = WorldProbeTests.Rooms();
        edited[0].Text = edited[0].Text.Replace("entity.a_lamp.light.intensity = 50", "entity.a_lamp.light.intensity = 120", StringComparison.Ordinal);
        edited[1].Text += WorldProbeTests.Lamp("new_lamp", new Vector3(12f, 3f, 1f), 30f);
        edited[2].Text = string.Concat(edited[2].Text.Split('\n').Where(line => !line.StartsWith("entity.c_lamp.", StringComparison.Ordinal)).Select(line => line + "\n"));
        Rewrite(view, edited);
        view.Draw(InRoom, settings);
        Assert.Equal((120f, 0f, 30f), (Lamp(view, "a_lamp"), Lamp(view, "c_lamp"), Lamp(view, "new_lamp")));

        // What the game sets is a share of what is written now, for as long as it sets it.
        view.World.Lights.Begin();
        view.World.Lights.Set("entity.a_lamp", new LightChange { Brightness = 0.5f });
        view.World.Lights.Set("entity.new_lamp", new LightChange { Brightness = 2f });
        view.World.Lights.End();
        view.Draw(InRoom, settings);
        Assert.Equal((60f, 60f), (Lamp(view, "a_lamp"), Lamp(view, "new_lamp")));
        view.World.Lights.Begin();
        view.World.Lights.End();
        view.Draw(InRoom, settings);
        Assert.Equal((120f, 30f), (Lamp(view, "a_lamp"), Lamp(view, "new_lamp")));

        // Written back: as when it was opened, and nothing is left of the lamp that came and went.
        Rewrite(view, WorldProbeTests.Rooms());
        view.Draw(InRoom, settings);
        Assert.Equal((50f, 80f, 0f), (Lamp(view, "a_lamp"), Lamp(view, "c_lamp"), Lamp(view, "new_lamp")));
        Assert.Single(view.World.Scene.Lights, light => light.Name == "a_lamp");
    }

    /// <summary>probe.realtime is not written: a lamp that the edited text marks as one the game changes (light.changes) turns the real-time probes on.</summary>
    [Fact]
    public void ALampMarkedInTheEditedTextTurnsTheRealTimeProbesOn()
    {
        var settings = StreamedView.Settings();
        settings.ProbeRealtime = null;
        using var view = _world.Open(settings, true, WorldProbeTests.Rooms());
        view.Draw(InRoom, settings);
        Assert.False(view.World.Scene.GiWindow!.IsWanted);

        var edited = WorldProbeTests.Rooms();
        edited[0].Text += "entity.a_lamp.light.changes = 1\n";
        Rewrite(view, edited);
        Assert.True(view.World.Scene.GiWindow.IsWanted);
        Assert.Equal(50f, Lamp(view, "a_lamp"));
    }

    [Fact]
    public void TheSunOfTheEditedTextReplacesTheOneOfTheOpenedText()
    {
        const string Sun = """
            entity.sun.light.color = 1 0.9 0.8
            entity.sun.light.intensity = {0}
            entity.sun.light.type = directional
            entity.sun.transform.position = 0 10 0
            entity.sun.transform.rotation = -50 30 0
            entity.sun.transform.scale = 1 1 1

            """;
        var settings = StreamedView.Settings(false);
        var rooms = WorldProbeTests.Rooms();
        rooms[0].Text += string.Format(Sun, 3);
        using var view = _world.Open(settings, true, rooms);
        view.Draw(InRoom, settings);
        Assert.Equal(3f, Assert.Single(view.World.Scene.Lights, light => light.Type == LightType.Directional).Intensity);

        var edited = WorldProbeTests.Rooms();
        edited[0].Text += string.Format(Sun, 7);
        Rewrite(view, edited);
        view.Draw(InRoom, settings);
        Assert.Equal(7f, Assert.Single(view.World.Scene.Lights, light => light.Type == LightType.Directional).Intensity);
    }
}
