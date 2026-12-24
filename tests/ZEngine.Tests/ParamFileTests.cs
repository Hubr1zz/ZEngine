using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Tests;

public sealed class ParamFileTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "zengine-tests-" + Path.GetRandomFileName());

    public ParamFileTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void ParsesNumbersTriplesStringsAndComments()
    {
        const string text = """
            # comment line
            camera.speed = 4          # trailing comment
            light.ambient = 0.03 0.035 0.045
            scene.name = shaft A2

            neg = -1.5e-1
            """;
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        Assert.True(file.TryGetFloat("camera.speed", out var speed));
        Assert.Equal(4f, speed);
        Assert.True(file.TryGetVec3("light.ambient", out var ambient));
        Assert.Equal(new Vector3(0.03f, 0.035f, 0.045f), ambient);
        Assert.True(file.TryGetString("scene.name", out var name));
        Assert.Equal("shaft A2", name);
        Assert.True(file.TryGetFloat("neg", out var negative));
        Assert.Equal(-0.15f, negative, 6);
        Assert.Equal(4, file.Keys.Count);
        Assert.False(file.TryGetFloat("scene.name", out _));
        Assert.False(file.TryGetVec3("camera.speed", out _));
        Assert.False(file.TryGetFloat("missing", out _));
    }

    [Theory]
    [InlineData("no equals sign", "line 1")]
    [InlineData("a = 1\n = 2", "line 2")]
    [InlineData("a =", "missing value")]
    [InlineData("a = 1\na = 2", "duplicate")]
    public void RejectsMalformedLines(string text, string expected)
    {
        Assert.False(ParamFile.TryParse(text, out _, out var error));
        Assert.Contains(expected, error);
    }

    [Fact]
    public void WatcherReloadsAndKeepsOldValuesOnError()
    {
        var path = Path.Combine(_directory, "test.params");
        File.WriteAllText(path, "clear.color = 0.1 0.2 0.3\n");
        var log = new StringWriter();
        var watcher = new ParamWatcher(path, log);
        Assert.False(watcher.Poll());

        WriteWithNewTimestamp(path, "clear.color = 0.1 0.2 0.3\nthis line is broken\n", 1);
        Assert.False(watcher.Poll());
        Assert.Contains("params error", log.ToString());
        Assert.Equal(new Vector3(0.1f, 0.2f, 0.3f), watcher.Current.GetVec3("clear.color", default));
        Assert.Equal(0, watcher.Version);

        WriteWithNewTimestamp(path, "clear.color = 1 0 0\n", 2);
        Assert.True(watcher.Poll());
        Assert.Contains("params reloaded", log.ToString());
        Assert.Equal(new Vector3(1f, 0f, 0f), watcher.Current.GetVec3("clear.color", default));
        Assert.Equal(1, watcher.Version);
        Assert.False(watcher.Poll());
    }

    [Fact]
    public void WatcherWaitsWhileTheFileIsEmpty()
    {
        var path = Path.Combine(_directory, "test.params");
        File.WriteAllText(path, "clear.color = 0.1 0.2 0.3\n");
        var log = new StringWriter();
        var watcher = new ParamWatcher(path, log);

        // A program that truncates before it writes: the keys are not gone, the content is on its way.
        WriteWithNewTimestamp(path, "", 1);
        Assert.False(watcher.Poll());
        Assert.Equal(0, watcher.Version);
        Assert.Equal(0, watcher.ErrorVersion);
        Assert.Equal(new Vector3(0.1f, 0.2f, 0.3f), watcher.Current.GetVec3("clear.color", default));

        WriteWithNewTimestamp(path, "clear.color = 1 0 0\n", 1);
        Assert.True(watcher.Poll());
        Assert.Equal(new Vector3(1f, 0f, 0f), watcher.Current.GetVec3("clear.color", default));
    }

    private static void WriteWithNewTimestamp(string path, string text, int step)
    {
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, new DateTime(2030, 1, 1, 0, 0, step, DateTimeKind.Utc));
    }
}
