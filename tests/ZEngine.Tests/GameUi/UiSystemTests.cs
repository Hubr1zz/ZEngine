using System.Numerics;
using ZEngine.UI;

namespace ZEngine.Tests.GameUi;

/// <summary>Moving through the engine's menus with pad, keyboard and mouse, and the player's settings behind them.</summary>
public sealed class UiSystemTests : IDisposable
{
    private readonly UiBench _bench = new();

    public void Dispose() => _bench.Dispose();

    private UiSystem System => _bench.System;

    private void OpenPause()
    {
        Assert.True(System.Open("pause"), System.Notice);
        _bench.Frame();
    }

    private void OpenSettings()
    {
        if (!System.IsOpen)
            OpenPause();
        _bench.Press(UiButtons.Down);
        _bench.Press(UiButtons.Confirm);
        Assert.Equal("settings", System.Current!.Name);
    }

    [Fact]
    public void ThePauseMenuWorksWithDirectionsAndConfirm()
    {
        OpenPause();
        Assert.Equal("resume", _bench.Focused);
        OpenSettings();
        Assert.Equal("master", _bench.Focused);
        _bench.Press(UiButtons.Back);
        Assert.Equal(("pause", "settings"), (System.Current!.Name, _bench.Focused));
        _bench.Press(UiButtons.Up);
        _bench.Press(UiButtons.Confirm);
        Assert.False(System.IsOpen);
    }

    [Fact]
    public void QuitIsAskedOfTheHost()
    {
        OpenPause();
        _bench.Press(UiButtons.Up);
        Assert.Equal("quit", _bench.Focused);
        _bench.Press(UiButtons.Confirm);
        Assert.True(System.QuitRequested);
    }

    [Fact]
    public void EveryRowOfTheSettingsIsReachedInOrder()
    {
        OpenSettings();
        var expected = System.Current!.Controls.Where(control => control.IsInteractive).Select(control => control.Name).ToArray();
        var seen = new List<string>();
        for (var i = 0; i < expected.Length; i++)
        {
            seen.Add(_bench.Focused);
            _bench.Press(UiButtons.Down);
        }
        Assert.Equal(expected, seen);
        Assert.Equal("master", _bench.Focused);
    }

    [Fact]
    public void SidewaysChangesTheValueAtOnce()
    {
        OpenSettings();
        _bench.Press(UiButtons.Left);
        Assert.Equal(0.95f, _bench.Settings.Get(PlayerSettings.MasterVolume), 3);
        Assert.Equal("95%", System.ValueText(System.Current!.Find("master")!));
        _bench.Press(UiButtons.Right);
        _bench.Press(UiButtons.Right);
        Assert.Equal(1f, _bench.Settings.Get(PlayerSettings.MasterVolume));
    }

    [Fact]
    public void AHeldDirectionRepeatsAfterAMoment()
    {
        OpenSettings();
        _bench.Frame(new UiFrameInput(UiButtons.Left, UiButtons.Left, default, false, false, false, 0f));
        for (var i = 0; i < 20; i++)
            _bench.Frame(new UiFrameInput(0, UiButtons.Left, default, false, false, false, 0f));
        Assert.Equal(0.95f, _bench.Settings.Get(PlayerSettings.MasterVolume), 3);
        for (var i = 0; i < 60; i++)
            _bench.Frame(new UiFrameInput(0, UiButtons.Left, default, false, false, false, 0f));
        Assert.InRange(_bench.Settings.Get(PlayerSettings.MasterVolume), 0.2f, 0.7f);
    }

    [Fact]
    public void AToggleAndADropdownTakeConfirm()
    {
        OpenSettings();
        var screen = System.Current!;
        screen.Focused = screen.Find("mouse_invert");
        _bench.Press(UiButtons.Confirm);
        Assert.True(_bench.Settings.IsOn(PlayerSettings.MouseInvertY));
        screen.Focused = screen.Find("window_mode");
        _bench.Press(UiButtons.Confirm);
        Assert.NotNull(screen.OpenList);
        _bench.Press(UiButtons.Down);
        Assert.Equal("window", _bench.Settings.Word(PlayerSettings.WindowMode));
        _bench.Press(UiButtons.Confirm);
        Assert.Equal(PlayerSettings.Fullscreen, _bench.Settings.Word(PlayerSettings.WindowMode));
        _bench.Press(UiButtons.Confirm);
        _bench.Press(UiButtons.Up);
        _bench.Press(UiButtons.Back);
        Assert.Equal(("settings", PlayerSettings.Fullscreen), (System.Current!.Name, _bench.Settings.Word(PlayerSettings.WindowMode)));
        Assert.Null(screen.OpenList);
    }

    [Fact]
    public void TheMouseFocusesClicksAndDrags()
    {
        OpenPause();
        Assert.True(System.UsesMouse);
        _bench.Press(UiButtons.Down);
        Assert.False(System.UsesMouse);
        _bench.Frame(new UiFrameInput(0, 0, _bench.Rect("quit").Center, true, false, false, 0f));
        Assert.Equal((true, "quit"), (System.UsesMouse, _bench.Focused));
        _bench.Click(_bench.Rect("settings").Center);
        Assert.Equal("settings", System.Current!.Name);
        var track = System.SliderTrack(System.Current.Find("music")!);
        _bench.Frame(new UiFrameInput(0, 0, new Vector2(track.X + track.Width / 2f, track.Center.Y), true, true, true, 0f));
        Assert.Equal(0.5f, _bench.Settings.Get(PlayerSettings.MusicVolume));
        // Dragging goes on outside the row.
        _bench.Frame(new UiFrameInput(0, 0, new Vector2(track.X + track.Width / 4f, 5f), true, false, true, 0f));
        Assert.Equal(0.25f, _bench.Settings.Get(PlayerSettings.MusicVolume));
        _bench.Frame(new UiFrameInput(0, 0, new Vector2(track.Right, 5f), true, false, false, 0f));
        Assert.Equal(0.25f, _bench.Settings.Get(PlayerSettings.MusicVolume));
    }

    [Fact]
    public void ADropdownTakesTheMouse()
    {
        _bench.Height = 1200;
        OpenSettings();
        _bench.Click(_bench.Rect("ui_scale").Center);
        var (list, first, count) = System.ListRect(System.Current!);
        Assert.Equal((0, 6), (first, count));
        _bench.Click(new Vector2(list.Center.X, list.Y + list.Height / 6f * 3.5f));
        Assert.Equal("1.5", _bench.Settings.Word(PlayerSettings.UiScale));
        // A click beside the open list closes it and does nothing else.
        _bench.Click(_bench.Rect("ui_scale").Center);
        _bench.Click(_bench.Rect("master").Center);
        Assert.Equal(1f, _bench.Settings.Get(PlayerSettings.MasterVolume));
        Assert.Null(System.Current!.OpenList);
    }

    [Fact]
    public void TheWheelScrollsTheListWithinItsContent()
    {
        _bench.Height = 500;
        OpenSettings();
        var list = System.Current!.Find("list")!;
        for (var i = 0; i < 50; i++)
            _bench.Frame(new UiFrameInput(0, 0, list.Rect.Center, false, false, false, -1f));
        Assert.Equal(list.Rect.Bottom, _bench.Rect("ui_scale").Bottom);
        for (var i = 0; i < 50; i++)
            _bench.Frame(new UiFrameInput(0, 0, list.Rect.Center, false, false, false, 1f));
        Assert.Equal(0f, list.Scroll);
    }

    [Fact]
    public void AnIdleMenuAllocatesNothingAndStandsStill()
    {
        OpenSettings();
        for (var i = 0; i < 120; i++)
            _bench.Frame();
        var version = System.Version;
        Assert.Equal(0.0, ManagedAllocation.PerFrame(300, _ => _bench.Frame()));
        Assert.Equal(version, System.Version);
    }

    [Fact]
    public void AScreenThatCannotOpenIsToldAndTheMenuStays()
    {
        OpenPause();
        _bench.Write("broken.ui", "control.a.type = nothing");
        Assert.False(System.Open("broken"));
        Assert.Contains("ui/broken.ui:1", System.Notice);
        Assert.Equal("pause", System.Current!.Name);
        _bench.Frame(seconds: 10f);
        Assert.Equal("", System.Notice);
    }

    [Theory]
    [InlineData(720, 1f, 1f, 1f)]
    [InlineData(1080, 1.5f, 1f, 1.5f)]
    [InlineData(2160, 1f, 1f, 2f)]
    [InlineData(720, 1f, 0.75f, 0.75f)]
    [InlineData(1440, 1f, 1f, 1.35f)]
    public void ScaleFollowsDisplayWindowAndPlayer(int height, float display, float player, float expected) => Assert.Equal(expected, UiSystem.ScaleFor(height, display, player), 3);

    [Fact]
    public void SettingsSurviveARestart()
    {
        var path = Path.Combine(_bench.Folder, "app", "settings.params");
        var settings = PlayerSettings.Create();
        var file = new SettingsFile(path, settings, TextWriter.Null);
        Assert.Equal("", file.Problem);
        settings.Set(PlayerSettings.MusicVolume, 0.42f);
        settings.Set(PlayerSettings.WindowMode, 1f);
        file.Update(0.1);
        Assert.False(File.Exists(path));
        file.Update(0.3);
        file.Update(0.3);
        Assert.True(File.Exists(path));
        var again = PlayerSettings.Create();
        Assert.Equal("", new SettingsFile(path, again, TextWriter.Null).Problem);
        Assert.Equal((0.4f, PlayerSettings.Fullscreen), (again.Get(PlayerSettings.MusicVolume), again.Word(PlayerSettings.WindowMode)));
    }

    [Fact]
    public void BrokenLinesGetTheirDefaultAndAreKept()
    {
        var path = Path.Combine(_bench.Folder, "settings.params");
        File.WriteAllText(path, "setting.audio.master = loud\n%%%\nsetting.audio.music = 0.5\nsetting.future = 3\n");
        var settings = PlayerSettings.Create();
        var file = new SettingsFile(path, settings, TextWriter.Null);
        Assert.Contains("2", file.Problem);
        Assert.Equal((1f, 0.5f), (settings.Get(PlayerSettings.MasterVolume), settings.Get(PlayerSettings.MusicVolume)));
        Assert.Contains("loud", File.ReadAllText(path + ".broken"));
    }
}
