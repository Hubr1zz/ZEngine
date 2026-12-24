using System.Text;
using ZEngine.Core;
using ZEngine.Tools;

namespace ZEngine.Tests;

/// <summary>Tuning panel model: live apply, save of only the edited lines with @tuned (D19), merge with outside edits.</summary>
public sealed class TuningSourceTests : IDisposable
{
    private const string Text = "# testbed\r\ncamera.speed = 4\r\nlight.exposure = 1   # stops\r\nlight.ambient = 0.03 0.035 0.045\r\nscene.palette_open = default\r\nfog.density = 0.02 @tuned\r\n";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "zengine-tests-" + Path.GetRandomFileName());
    private readonly string _path;
    private readonly List<ParamFile> _applied = [];

    public TuningSourceTests()
    {
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "test.params");
        File.WriteAllText(_path, Text);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private TuningSource Create() => new(_path, _applied.Add);

    [Fact]
    public void EditAppliesAtOnceWithoutWriting()
    {
        var source = Create();
        source.SetValue("light.exposure", "0.01");
        Assert.Single(_applied);
        Assert.Equal(0.01f, _applied[0].GetFloat("light.exposure", 0f));
        Assert.Equal(4f, _applied[0].GetFloat("camera.speed", 0f));
        Assert.True(source.IsEdited("light.exposure"));
        Assert.Equal(1, source.EditCount);
        Assert.Equal(Text, File.ReadAllText(_path));
    }

    [Fact]
    public void SaveRewritesOnlyEditedLinesWithTunedMarker()
    {
        var source = Create();
        source.SetValue("light.exposure", "0.01");
        source.SetValue("light.ambient", "0.1 0.2 0.3");
        Assert.Equal(2, source.Save(out var missing));
        Assert.Empty(missing);
        var expected = Text.Replace("light.exposure = 1   # stops", "light.exposure = 0.01 @tuned   # stops").Replace("light.ambient = 0.03 0.035 0.045", "light.ambient = 0.1 0.2 0.3 @tuned");
        Assert.Equal(expected, File.ReadAllText(_path));
        Assert.Equal(0, source.EditCount);
        Assert.True(source.Entries.Single(entry => entry.Key == "light.exposure").Tuned);
    }

    [Fact]
    public void TunedToggleMarksAndUnmarksWithoutChangingValues()
    {
        var source = Create();
        source.SetTuned("camera.speed", true);
        source.SetTuned("fog.density", false);
        Assert.Empty(_applied);
        Assert.Equal(2, source.Save(out _));
        var expected = Text.Replace("camera.speed = 4", "camera.speed = 4 @tuned").Replace("fog.density = 0.02 @tuned", "fog.density = 0.02");
        Assert.Equal(expected, File.ReadAllText(_path));
    }

    [Fact]
    public void AnEmptyFileOnDiskKeepsTheEdits()
    {
        var source = Create();
        source.SetValue("light.exposure", "0.01");
        // Another program has truncated the file and not written it yet.
        File.WriteAllText(_path, "");
        source.Reload();
        Assert.Equal(1, source.EditCount);
        Assert.Equal(5, source.Entries.Count);
        Assert.Throws<IOException>(() => source.Save(out _));
        Assert.Equal(1, source.EditCount);

        File.WriteAllText(_path, Text);
        Assert.Equal(1, source.Save(out var missing));
        Assert.Empty(missing);
        Assert.Equal(Text.Replace("light.exposure = 1   # stops", "light.exposure = 0.01 @tuned   # stops"), File.ReadAllText(_path));
    }

    [Fact]
    public void EditBackToFileValueIsNoEdit()
    {
        var source = Create();
        source.SetValue("camera.speed", "5");
        source.SetTuned("camera.speed", false);
        source.SetValue("camera.speed", "4");
        source.SetTuned("camera.speed", false);
        Assert.Equal(0, source.EditCount);
        Assert.Equal(0, source.Save(out _));
        Assert.Equal(Text, File.ReadAllText(_path));
    }

    [Fact]
    public void RevertAppliesFileValuesAgain()
    {
        var source = Create();
        source.SetValue("light.exposure", "3");
        source.Revert();
        Assert.Equal(0, source.EditCount);
        Assert.Equal(1f, _applied[^1].GetFloat("light.exposure", 0f));
        Assert.Equal(Text, File.ReadAllText(_path));
    }

    [Fact]
    public void OutsideEditIsKeptUnderUnsavedEdits()
    {
        var source = Create();
        source.SetValue("light.exposure", "0.5");
        File.WriteAllText(_path, Text.Replace("camera.speed = 4", "camera.speed = 6"));
        source.Reload();
        Assert.True(source.ChangedOnDiskWhileEdited);
        Assert.Equal(0.5f, _applied[^1].GetFloat("light.exposure", 0f));
        Assert.Equal(6f, _applied[^1].GetFloat("camera.speed", 0f));
        Assert.Equal(1, source.Save(out _));
        var expected = Text.Replace("camera.speed = 4", "camera.speed = 6").Replace("light.exposure = 1   # stops", "light.exposure = 0.5 @tuned   # stops");
        Assert.Equal(expected, File.ReadAllText(_path));
        Assert.False(source.ChangedOnDiskWhileEdited);
    }

    [Fact]
    public void KeyRemovedOutsideIsReportedOnSave()
    {
        var source = Create();
        source.SetValue("camera.speed", "7");
        source.SetValue("light.exposure", "2");
        var withoutSpeed = Text.Replace("camera.speed = 4\r\n", "");
        File.WriteAllText(_path, withoutSpeed);
        Assert.Equal(1, source.Save(out var missing));
        Assert.Equal(["camera.speed"], missing);
        Assert.Equal(withoutSpeed.Replace("light.exposure = 1 ", "light.exposure = 2 @tuned "), File.ReadAllText(_path));
    }

    [Fact]
    public void Utf8BomIsKept()
    {
        File.WriteAllText(_path, Text, new UTF8Encoding(true));
        var source = Create();
        source.SetValue("camera.speed", "5");
        source.Save(out _);
        var bytes = File.ReadAllBytes(_path);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        Assert.Equal(Text.Replace("camera.speed = 4", "camera.speed = 5 @tuned"), Encoding.UTF8.GetString(bytes[3..]));
    }

    [Fact]
    public void InvalidValueIsIgnored()
    {
        var source = Create();
        source.SetValue("scene.palette_open", "a # b");
        source.SetValue("scene.palette_open", "");
        Assert.Equal(0, source.EditCount);
        Assert.Empty(_applied);
    }

    [Theory]
    [InlineData("1", 2)]
    [InlineData("2048", 0)]
    [InlineData("0.003", 3)]
    [InlineData("0", 3)]
    [InlineData("0.03 0.035 0.045", 3)]
    [InlineData("0.1234567", 6)]
    public void DecimalsFollowMagnitudeAndText(string text, int decimals)
    {
        Assert.Equal(decimals, ParamValueFormat.Decimals(text));
    }

    [Theory]
    [InlineData(1.4f, 2, "1.4")]
    [InlineData(2048f, 0, "2048")]
    [InlineData(0.01f, 3, "0.01")]
    [InlineData(-0.0001f, 2, "0")]
    [InlineData(-1.25f, 3, "-1.25")]
    public void FormatDropsTrailingZeros(float value, int decimals, string expected)
    {
        Assert.Equal(expected, ParamValueFormat.Format(value, decimals));
    }

    [Theory]
    [InlineData("light.ambient", true)]
    [InlineData("clear.color", true)]
    [InlineData("light.lamp.tint", true)]
    [InlineData("camera.position", false)]
    [InlineData("color.scale", false)]
    public void ColorKeysByLastSegment(string key, bool isColor)
    {
        Assert.Equal(isColor, TuningPanel.IsColorKey(key));
    }
}
