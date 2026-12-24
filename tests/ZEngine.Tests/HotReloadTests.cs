using ZEngine.Core.HotReload;
using ZEngine.Render;

namespace ZEngine.Tests;

public sealed class HotReloadTests
{
    private const string Common = "// #file common.wgsl\nfn a() {}\nfn b() {}\n// #end common.wgsl\n";
    private const string Present = "// #file present.wgsl\nfn c() {}\nlet x = ;\n// #end present.wgsl\n";

    [Fact]
    public void LoadWrapsFileInMarkers()
    {
        var source = ShaderLibrary.Load("present.wgsl");
        Assert.StartsWith("// #file present.wgsl\n", source);
        Assert.EndsWith("// #end present.wgsl\n", source);
        Assert.Equal(["present.wgsl"], ShaderLibrary.Includes(source));
    }

    [Fact]
    public void MapsAssembledLineBackToFileLine()
    {
        var source = Common + "// generated\n" + Present;
        Assert.Equal(("common.wgsl", 2), ShaderLibrary.MapLine(source, 3));
        Assert.Equal(((string?)null, 5), ShaderLibrary.MapLine(source, 5));
        Assert.Equal(("present.wgsl", 2), ShaderLibrary.MapLine(source, 8));
    }

    [Fact]
    public void MapsNagaPosition()
    {
        var source = Common + Present;
        var error = "Shader 'x' parsing error: expected expression\n   ┌─ wgsl:7:9\n";
        Assert.Equal(("present.wgsl", 2, 9), ShaderLibrary.MapLocation(source, error));
        Assert.Equal(((string?)null, 0, 0), ShaderLibrary.MapLocation(source, "no position"));
    }

    [Fact]
    public void SubstituteReplacesOnlyThatFile()
    {
        var source = Common + "// generated\n" + Present;
        var fresh = "// #file present.wgsl\nfn c() { return; }\n// #end present.wgsl\n";
        var result = ShaderLibrary.Substitute(source, "present.wgsl", fresh);
        Assert.Equal(Common + "// generated\n" + fresh, result);
        Assert.Equal(source, ShaderLibrary.Substitute(source, "other.wgsl", fresh));
    }

    [Fact]
    public void JournalStateFollowsOpenIssues()
    {
        var directory = Directory.CreateTempSubdirectory("zengine-hotreload-");
        try
        {
            var journal = new HotReloadJournal(Path.Combine(directory.FullName, HotReloadJournal.FileName), TextWriter.Null, null);
            var start = DateTime.Now;
            Assert.Equal(HotReloadStatus.Idle, journal.Status(start));
            journal.Add(new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Applied, "着色器", "a.wgsl", "ok") { Time = start });
            Assert.Equal(HotReloadStatus.Applied, journal.Status(start.AddSeconds(0.5)));
            Assert.Equal(HotReloadStatus.Idle, journal.Status(start.AddSeconds(2)));

            journal.Add(new HotReloadRecord(HotReloadLayer.Code, HotReloadOutcome.NeedsRestart, "代码", "X.cs", "ENC0030") { Key = "enc" });
            Assert.Equal(HotReloadStatus.NeedsRestart, journal.Status(start.AddSeconds(2)));
            journal.Add(new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Failed, "着色器", "a.wgsl", "parse") { Line = 3, Column = 4, Detail = "line one\nline two" });
            Assert.Equal(HotReloadStatus.Failed, journal.Status(start.AddSeconds(2)));

            // A layer 1 success clears only its own key; a layer 2 success clears every layer 2 issue.
            journal.Add(new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Applied, "着色器", "a.wgsl", "ok") { Time = start });
            Assert.Equal(HotReloadStatus.NeedsRestart, journal.Status(start.AddSeconds(2)));
            journal.Add(new HotReloadRecord(HotReloadLayer.Code, HotReloadOutcome.Applied, "类型", "Renderer", "ok") { Time = start, Key = "code" });
            Assert.Equal(HotReloadStatus.Idle, journal.Status(start.AddSeconds(2)));

            var log = File.ReadAllLines(journal.LogPath);
            Assert.StartsWith("#", log[0]);
            Assert.Contains(log, line => line.EndsWith("\tL1\tfailed\t着色器\ta.wgsl:3:4\tparse", StringComparison.Ordinal));
            Assert.Contains("    line two", log);
            Assert.Contains(log, line => line.Contains("\tL2\trestart\t代码\tX.cs\tENC0030", StringComparison.Ordinal));
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
