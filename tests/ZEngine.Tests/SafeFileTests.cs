using ZEngine.Core;

namespace ZEngine.Tests;

public sealed class SafeFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("zengine-safefile").FullName;

    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public void ReplacesOnlyWhenAsked()
    {
        var path = Write("target", "old");
        var temporary = Write("temporary", "new");
        Assert.Throws<IOException>(() => SafeFile.Move(temporary, path, false));
        Assert.Equal("old", File.ReadAllText(path));
        SafeFile.Move(temporary, path, true);
        Assert.Equal("new", File.ReadAllText(path));
        Assert.False(File.Exists(temporary));
    }

    [Fact]
    public void ThreadsReplacingOneFileAllFinish()
    {
        var path = Path.Combine(_directory, "shared");
        Parallel.For(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => SafeFile.Move(Write($"{i}.tmp", "content"), path, true));
        Assert.Equal("content", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_directory));
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, text);
        return path;
    }
}
