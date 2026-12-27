using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Simulation;
using ZEngine.Tools;

namespace ZTestbed;

/// <summary>
/// The 天气 and 大气 panels of a window run and of the editor. In play what the person sets goes into the simulation input,
/// so it is in the replay; otherwise it drives a local preview that 写回 stores in the parameter file.
/// </summary>
internal sealed class WeatherTool
{
    private readonly ToolsHost _tools;
    private readonly RenderSettings _settings;
    private readonly WeatherRates _rates;
    private Weather _preview;
    private (float Hour, bool IsHeld) _settingsDay;
    private PlaySession? _play;

    public WeatherTool(ToolsHost tools, RenderSettings settings, AtmosphereSource atmosphere, WeatherRates rates)
    {
        _tools = tools;
        _settings = settings;
        _rates = rates;
        var state = settings.Rain.State;
        _preview = new Weather { Rain = state.Rain, Surface = state.Surface, Puddle = state.Puddle, DrySecondsElapsed = state.DrySeconds };
        tools.Weather.Target = state.Rain;
        tools.Atmosphere.Use(atmosphere, settings);
        TakeSettingsDay();
    }

    /// <summary>Once per frame, after the panels were drawn.</summary>
    public void Update(Renderer renderer, PlaySession? play, double seconds)
    {
        var panel = _tools.Weather;
        panel.Available = renderer.RainMap != null || _settings.Atmosphere != null;
        panel.StormStart = _settings.Rain.Storm.Start;
        UpdateSplashes(renderer);
        renderer.SetAtmosphereWeights(_tools.AtmosphereWeights);
        panel.ShowProfiles(_settings.Atmosphere, renderer.Atmosphere.Weights);
        if (play != _play)
        {
            _play = play;
            // A new run starts with the game's own rain.
            panel.IsOverriding = false;
            if (play != null)
                panel.IsDayHeld = play.IsDayHeld;
            else
                TakeSettingsDay();
        }
        var rain = UpdateRain(play, seconds);
        renderer.SetWeather(rain);
        panel.Show = new Vector4(rain.Rain, rain.Surface, rain.Puddle, rain.DrySeconds);
        UpdateDay(renderer, play);
        if (panel.TakeWriteBack())
            WriteBack(rain);
    }

    /// <summary>Only how the rain looks, so also in play an edit of the parameter file and not in the replay.</summary>
    private void UpdateSplashes(Renderer renderer)
    {
        var panel = _tools.Weather;
        var rain = _settings.Rain;
        var (ground, water) = panel.TakeSplashes();
        EditSplash("rain.splash_ground", ground);
        EditSplash("rain.splash_water", water);
        var isFalling = renderer.HasFallingRain;
        panel.SplashGround = isFalling ? rain.SplashGround : null;
        panel.SplashWater = isFalling && renderer.HasWater ? rain.SplashWater : null;
    }

    private void EditSplash(string key, Vector2? splash)
    {
        if (splash is not { } value)
            return;
        var isEdited = _tools.EditParam(key, FormattableString.Invariant($"{value.X:0.##} {value.Y:0.##}"));
        _tools.Weather.Problem = isEdited ? "" : $"这个场景的 .params 里没有 {key}，加上一行 {key} = 1 1 才能调";
    }

    private RainState UpdateRain(PlaySession? play, double seconds)
    {
        var panel = _tools.Weather;
        panel.Recording = play is { HasWeather: true };
        panel.GameTarget = null;
        if (play is { HasWeather: true })
        {
            panel.GameTarget = play.GameRain;
            play.RainOverride = Override(panel);
            return play.Weather;
        }
        _preview.Step(panel.Target, (float)Math.Min(seconds, 0.1), _rates);
        return new RainState(_preview.Rain, _preview.Surface, _preview.Puddle, _preview.DrySecondsElapsed);
    }

    // The game decides the rain: the panel only overrides once the person moved it, until 交还游戏. A game that does not
    // decide has the panel as its only source, as before (no rain is then "no override", the same thing).
    private static float? Override(WeatherPanel panel)
    {
        if (panel.GameTarget != null)
            return panel.IsOverriding ? panel.Target : null;
        if (panel.Target > 0f)
            return panel.Target;
        return null;
    }

    private void UpdateDay(Renderer renderer, PlaySession? play)
    {
        var panel = _tools.Weather;
        var asked = panel.TakeHour();
        panel.HasDay = _settings.Atmosphere?.ProfileOf(AtmosphereSet.Night) != null && (play == null || play.Day != null);
        if (play?.Day is { } day)
        {
            if (asked != null)
                play.DayHour = asked;
            play.IsDayHeld = panel.IsDayHeld;
            // While dragged the slider follows the hand, not the tick before.
            (panel.Hour, panel.Night) = (asked ?? day.Hour, day.Night);
            renderer.SetNight(day.Night);
            return;
        }
        if ((_settings.DayHour, _settings.IsDayHeld) != _settingsDay)
            TakeSettingsDay();
        panel.Hour = asked ?? panel.Hour;
        panel.Night = _settings.DayTimes.Night(panel.Hour);
        renderer.SetNight(panel.Night);
    }

    private void TakeSettingsDay()
    {
        _settingsDay = (_settings.DayHour, _settings.IsDayHeld);
        (_tools.Weather.Hour, _tools.Weather.IsDayHeld) = _settingsDay;
    }

    private void WriteBack(RainState rain)
    {
        var panel = _tools.Weather;
        var isWritten = _tools.EditParam("rain.state", FormattableString.Invariant($"{rain.Rain:0.###} {rain.Surface:0.###} {rain.Puddle:0.###} {rain.DrySeconds:0.#}"));
        panel.Problem = isWritten ? "" : "这个场景的 .params 里没有 rain.state，雨写不回去";
        if (!panel.HasDay)
            return;
        isWritten = _tools.EditParam("day.hour", FormattableString.Invariant($"{panel.Hour:0.##}")) && _tools.EditParam("day.flow", panel.IsDayHeld ? "0" : "1");
        if (!isWritten)
            panel.Problem = "这个场景的 .params 里没有 day.hour 和 day.flow，时间写不回去";
    }
}
