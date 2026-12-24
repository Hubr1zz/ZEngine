using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Tools;

namespace ZEngine.Tests;

/// <summary>The 大气 and 天气 panels without their drawing: editing an .atmos file and setting the shares of the profiles.</summary>
public sealed class AtmosphereEditTests : IDisposable
{
    private const string NightText = "# Night\r\nsun.intensity = 0.05   # moon\r\nsky.fog = 0.2\r\nbloom.intensity = 0.05\r\n";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "zengine-atmos-" + Guid.NewGuid().ToString("N"));
    private readonly RenderSettings _settings = new() { AtmosphereFolder = "atmos" };
    private readonly AtmosphereSource _source;
    private readonly string _path;

    public AtmosphereEditTests()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "atmos"));
        _path = Path.Combine(_folder, "atmos", "night.atmos");
        File.WriteAllText(_path, NightText);
        _source = new AtmosphereSource(_settings, new PaletteSource(_settings, _folder, TextWriter.Null), TextWriter.Null);
    }

    public void Dispose() => Directory.Delete(_folder, true);

    private float? Shown(AtmosphereField field) => _settings.Atmosphere!.ProfileOf(AtmosphereSet.Night)!.Values[(int)field];

    [Fact]
    public void AChangeShowsAtOnceAndIsWrittenOnCommit()
    {
        var edit = new AtmosphereEdit(_source, _settings, _path);
        edit.Set("sun.intensity", "0.1", true);
        edit.Set("sky.intensity", "0.3", true);
        edit.Set("bloom.intensity", null, false);
        Assert.Equal(0.1f, Shown(AtmosphereField.SunIntensity));
        Assert.Equal(0.3f, Shown(AtmosphereField.SkyIntensity));
        Assert.Null(Shown(AtmosphereField.BloomIntensity));
        Assert.Equal(NightText, File.ReadAllText(_path));

        edit.Commit();
        Assert.Equal("", edit.Error);
        Assert.Equal("# Night\r\nsun.intensity = 0.1 @tuned   # moon\r\nsky.fog = 0.2\r\nsky.intensity = 0.3 @tuned\r\n", File.ReadAllText(_path));
    }

    [Fact]
    public void ACommitKeepsWhatOthersChangedMeanwhile()
    {
        var edit = new AtmosphereEdit(_source, _settings, _path);
        edit.Set("sun.intensity", "0.1", true);
        File.WriteAllText(_path, NightText.Replace("sky.fog = 0.2", "sky.fog = 0.7"));
        edit.Commit();
        Assert.Contains("sky.fog = 0.7", File.ReadAllText(_path));
        Assert.Contains("sun.intensity = 0.1 @tuned", File.ReadAllText(_path));
    }

    [Fact]
    public void UndoBringsTheFileBackUnlessSomebodyElseChangedIt()
    {
        var edit = new AtmosphereEdit(_source, _settings, _path);
        edit.Set("sun.intensity", "0.1", true);
        edit.Commit();
        edit.Undo();
        Assert.Equal(NightText, File.ReadAllText(_path));
        Assert.Equal(0.05f, Shown(AtmosphereField.SunIntensity));
        Assert.False(edit.CanUndo);

        edit.Set("sun.intensity", "0.1", true);
        edit.Commit();
        File.AppendAllText(_path, "fog.density = 0.01\r\n");
        var others = File.ReadAllText(_path);
        edit.Undo();
        Assert.Equal(others, File.ReadAllText(_path));
        Assert.NotEqual("", edit.Error);
        Assert.False(edit.CanUndo);
    }

    [Fact]
    public void AFailedCommitKeepsTheChangeForTheNextTry()
    {
        var edit = new AtmosphereEdit(_source, _settings, _path);
        edit.Set("sun.intensity", "0.1", true);
        File.WriteAllText(_path, "this is no parameter file");
        edit.Commit();
        Assert.NotEqual("", edit.Error);
        Assert.Equal("this is no parameter file", File.ReadAllText(_path));

        File.WriteAllText(_path, NightText);
        edit.Retry();
        Assert.Equal("", edit.Error);
        Assert.Contains("sun.intensity = 0.1 @tuned", File.ReadAllText(_path));
    }

    [Fact]
    public void AWrongValueIsNeverWritten()
    {
        var edit = new AtmosphereEdit(_source, _settings, _path);
        edit.Set("sky.fog", "7", true);
        Assert.NotEqual("", edit.Error);
        edit.Commit();
        edit.Retry();
        Assert.NotEqual("", edit.Error);
        Assert.Equal(NightText, File.ReadAllText(_path));
        edit.Set("sky.fog", "0.7", true);
        edit.Commit();
        Assert.Equal("", edit.Error);
        Assert.Contains("sky.fog = 0.7 @tuned", File.ReadAllText(_path));
    }

    [Fact]
    public void AFileBrokenByOthersIsNotTakenForAFailedWrite()
    {
        var edit = new AtmosphereEdit(_source, _settings, _path);
        File.WriteAllText(_path, "sun.brightness = 1");
        edit.Reload();
        Assert.Equal("", edit.Error);
    }

    [Fact]
    public void ABrokenFileIsReportedUntilItIsRepaired()
    {
        var version = _source.Version;
        File.WriteAllText(_path, "sun.brightness = 1");
        Assert.False(_source.Poll(_settings));
        Assert.Contains("sun.brightness", _source.Error);
        Assert.NotEqual(version, _source.Version);
        Assert.Equal(0.05f, Shown(AtmosphereField.SunIntensity));

        File.WriteAllText(_path, "sun.intensity = 0.25\n");
        Assert.True(_source.Poll(_settings));
        Assert.Equal("", _source.Error);
        Assert.Equal(0.25f, Shown(AtmosphereField.SunIntensity));
    }

    [Theory]
    [InlineData(1f, 0f, 0f, 0f, 1, 0.4f, 0.6f, 0.4f, 0f, 0f)]
    [InlineData(0.5f, 0.25f, 0.25f, 0f, 0, 0.8f, 0.8f, 0.1f, 0.1f, 0f)]
    [InlineData(1f, 0f, 0f, 0f, 0, 0.7f, 0.7f, 0.3f, 0f, 0f)]
    [InlineData(0f, 1f, 0f, 0f, 1, 0.7f, 0.3f, 0.7f, 0f, 0f)]
    public void TheOtherSharesMakeRoomForTheOneThatIsSet(float clear, float rain, float night, float nightRain, int moved, float value, float x, float y, float z, float w)
    {
        var set = new AtmosphereSet([Profile(AtmosphereSet.Rain), Profile(AtmosphereSet.Night)]);
        var result = WeatherPanel.Moved(set, new Vector4(clear, rain, night, nightRain), moved, value);
        Assert.True(Vector4.Distance(new Vector4(x, y, z, w), result) < 1e-5f, result.ToString());
    }

    [Fact]
    public void SharesWithoutAFileCountForTheProfileTheyLookLike()
    {
        var night = Profile(AtmosphereSet.Night, 0.2f);
        var set = new AtmosphereSet([night]);
        var atmosphere = AtmosphereSet.Blend(set, _settings, new Vector4(0.1f, 0.2f, 0.3f, 0.4f));
        Assert.Equal(0.3f * 1f + 0.7f * 0.2f, atmosphere[AtmosphereField.SunIntensity], 5);
        Assert.True(Vector4.Distance(new Vector4(0.3f, 0f, 0.7f, 0f), atmosphere.Weights) < 1e-5f);
    }

    private static AtmosphereProfile Profile(string weather, float sun = 1f)
    {
        var values = new float?[AtmosphereSet.FieldCount];
        values[(int)AtmosphereField.SunIntensity] = sun;
        return new AtmosphereProfile(weather, values, null, null);
    }
}
