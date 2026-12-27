using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Tools.Kit;

namespace ZEngine.Tools;

/// <summary>
/// 天气 panel (引擎内表现设计.md 第 21 条): rainfall slider, 停雨 button and read-outs of the weather, the time of day, and
/// the shares of the atmosphere profiles (第 11 条). Plain values only: the host copies <see cref="Target"/> and the time into
/// the simulation input (play, recorded in the replay) or into a local preview, and sets <see cref="Show"/> every frame.
/// Outside play, 写回 asks the host to store the shown state in <c>rain.state</c> and <c>day.*</c>
/// (<see cref="TakeWriteBack"/>). The shares (<see cref="Weights"/>) only change the picture, until the panel is closed.
/// </summary>
public sealed class WeatherPanel
{
    internal const float Width = 280f;

    private readonly UiField[] _shares = new UiField[AtmosphereSet.MaxProfiles];
    private AtmosphereSet? _set;
    private bool _writeBack;
    private Vector2? _askedGround;
    private Vector2? _askedWater;
    private float? _askedHour;
    private bool _isOpen;

    /// <summary>True when the scene has rain wetness; without it the toolbar shows no 天气 button.</summary>
    public bool Available { get; set; }

    internal bool IsShown => Available && Open;

    /// <summary>True in play: changes go into the replay.</summary>
    public bool Recording { get; set; }

    public bool Open
    {
        get => _isOpen;
        set
        {
            _isOpen = value;
            if (!value)
                Weights = null;
        }
    }

    /// <summary>Target rain intensity 0..1 set by the slider and 停雨.</summary>
    public float Target { get; set; }

    /// <summary>The rain the game asks for (play, a game that decides its rain), or null: the panel is the only source.</summary>
    public float? GameTarget { get; set; }

    /// <summary>
    /// With a <see cref="GameTarget"/>: <see cref="Target"/> overrides the game, from the moment the person moves the slider or
    /// presses 停雨 until 交还游戏 (表现通道设计.md 第 2 节).
    /// </summary>
    public bool IsOverriding { get; set; }

    /// <summary>The rain asked for right now: the panel's, or the game's while the panel does not override it.</summary>
    internal float Asked => GameTarget is { } game && !IsOverriding ? game : Target;

    /// <summary>Rainfall at which the storm of the scene begins (rain.storm); 1 = it has none.</summary>
    public float StormStart { get; set; } = 1f;

    /// <summary>The droplets of the rain on the ground: how many and how large, times what the particle types say. Null = the scene has no falling rain.</summary>
    public Vector2? SplashGround { get; set; }

    /// <summary>The same on water; null = the scene has none.</summary>
    public Vector2? SplashWater { get; set; }

    /// <summary>The weather shown in the read-outs: rain, surface water, puddles, seconds since the rain stopped.</summary>
    public Vector4 Show { get; set; }

    /// <summary>The scene has a night (<see cref="AtmosphereSet.Night"/>) and, in play, the game a clock.</summary>
    public bool HasDay { get; set; }

    /// <summary>Time of day shown, 0..24; the host sets it, <see cref="TakeHour"/> gives the one the person chose.</summary>
    public float Hour { get; set; }

    /// <summary>The clock stands still.</summary>
    public bool IsDayHeld { get; set; }

    /// <summary>Share of the night at <see cref="Hour"/>.</summary>
    public float Night { get; set; }

    /// <summary>Why the last 写回 did not work, or "".</summary>
    public string Problem { get; set; } = "";

    /// <summary>The shares of the profiles the person set for the picture, or null: as weather and time say.</summary>
    public Vector4? Weights { get; private set; }

    /// <summary>The profiles and the shares of the last frame.</summary>
    public void ShowProfiles(AtmosphereSet? set, Vector4 weights)
    {
        Shares = weights;
        if (set == _set)
            return;
        _set = set;
        for (var i = 0; i < _shares.Length; i++)
        {
            var weather = AtmosphereSet.Weathers[i];
            var hint = set?.ProfileOf(weather) == null ? "没有 clear.atmos，就是 .params 的样子" : $"{weather}.atmos";
            _shares[i] = new UiField(AtmosphereNames.Of(weather)) { Id = weather, Tooltip = hint };
        }
    }

    private Vector4 Shares { get; set; }

    /// <summary>The time the person chose since the last call, or null.</summary>
    public float? TakeHour()
    {
        var hour = _askedHour;
        _askedHour = null;
        return hour;
    }

    /// <summary>The droplets on the ground and on water the person chose since the last call, or null.</summary>
    public (Vector2? Ground, Vector2? Water) TakeSplashes()
    {
        var asked = (_askedGround, _askedWater);
        _askedGround = _askedWater = null;
        return asked;
    }

    /// <summary>True once after 写回 was clicked.</summary>
    public bool TakeWriteBack()
    {
        var requested = _writeBack;
        _writeBack = false;
        return requested;
    }

    /// <summary>Toolbar button with the state dot: filled while it rains, hollow while drying, none when dry.</summary>
    internal void DrawToolbarButton(Ui ui)
    {
        if (!Available)
            return;
        ui.SameRow();
        if (ui.Button("天气", UiButtonKind.Quiet, UiIcon.Weather, "降雨量、停雨和潮湿程度（雨淋潮湿）", Open))
            Open = !Open;
        ui.Anchor("toolbar.weather");
        if (Show.X >= 0.01f)
            ui.Badge(ui.Theme.DataWater);
        else if (Show.Y >= 0.02f || Show.Z >= 0.02f)
            ui.Badge(ui.Theme.DataWater, hollow: true);
    }

    /// <param name="besideRight">Points taken by a panel at the right edge of the view (the tuning panel), 0 without one.</param>
    /// <param name="top">Points to leave free above: the menu row of the editor.</param>
    internal void Draw(Ui ui, float besideRight, float top)
    {
        if (!Available || !Open)
            return;
        var open = true;
        using (var panel = ui.Panel("weather", "天气", ref open, Placement(ui, besideRight, top)))
        {
            if (panel.Visible)
                DrawContents(ui);
        }
        Open = open;
    }

    /// <summary>Top right; left of the panel there; in a narrow view below the toolbar.</summary>
    private static UiPlacement Placement(Ui ui, float besideRight, float top)
    {
        var fits = ui.ViewSize.X >= ui.Points(besideRight + Width + 120f);
        if (fits)
            return new UiPlacement(UiAnchor.TopRight, Width, 0f, new Vector2(besideRight, top), Pinned: true);
        return new UiPlacement(UiAnchor.TopLeft, Width, 0f, new Vector2(0f, ToolsHost.BelowToolbar), Pinned: true);
    }

    private void DrawContents(Ui ui)
    {
        ui.Muted(Recording ? "进入回放" : HasDay ? "预览：写回后存入 rain.state 和 day.hour" : "预览：写回后存入 rain.state");
        var target = Asked;
        var tooltip = GameTarget == null ? "目标降雨量 0..1（weather.rain）；实际的雨几秒内跟上" : "目标降雨量 0..1（weather.rain）；现在由游戏决定，拖动后改由这里决定，直到交还游戏";
        if (ui.Number(new UiField("降雨量") { Tooltip = tooltip }, ref target, 0f, new UiRange(0f, 1f)).Changed)
            Override(target);
        ui.Anchor("weather.rain");
        DrawGameRain(ui);
        ui.Space();
        ui.Meter("表面水量", Show.Y, $"{Show.Y:0.00}", ui.Theme.DataWater, $"weather.surface = {Show.Y:0.000}");
        ui.Meter("积水", Show.Z, $"{Show.Z:0.00}", ui.Theme.DataPuddle, $"weather.puddle = {Show.Z:0.000}");
        if (Show.X >= 0.01f)
            ui.Muted($"下雨中：{RainName(Show.X, StormStart)}（降雨量 {Show.X:0.00}）");
        else
            ui.Muted($"雨停 {Show.W:0} s");
        if (HasDay)
            DrawDay(ui);
        ui.Space();
        using (ui.Disabled(Asked <= 0f))
        {
            if (ui.Button("停雨"))
                Override(0f);
        }
        if (!Recording)
        {
            ui.SameRow();
            if (ui.Button("写回", tooltip: HasDay ? "把当前的雨和水写进 rain.state，时间写进 day.hour、day.flow（调参面板里保存）" : "把当前的降雨量、表面水量、积水和雨停秒数写进 rain.state（调参面板里保存）"))
                _writeBack = true;
            ui.Anchor("weather.write");
        }
        if (Problem.Length > 0)
            ui.Notice(UiTone.Warning, Problem);
        DrawSplashes(ui);
        DrawProfiles(ui);
    }

    private void Override(float target)
    {
        Target = target;
        IsOverriding = GameTarget != null;
    }

    // Who decides the rain, when the game can: the game's wish, and while overridden the way back.
    private void DrawGameRain(Ui ui)
    {
        if (GameTarget is not { } game)
            return;
        if (!IsOverriding)
        {
            ui.Muted($"由游戏决定（游戏要的雨 {game:0.00}）");
            return;
        }
        if (ui.Notice(UiTone.Warning, $"覆盖中：游戏要的雨是 {game:0.00}", "交还游戏"))
            IsOverriding = false;
        ui.Anchor("weather.return");
    }

    private void DrawSplashes(Ui ui)
    {
        if (SplashGround is not { } ground)
            return;
        ui.Space();
        ui.Line();
        ui.Muted("水珠（在调参面板里保存）");
        if (DrawSplash(ui, "地面", "ground", ref ground))
            _askedGround = ground;
        if (SplashWater is { } water && DrawSplash(ui, "水面", "water", ref water))
            _askedWater = water;
    }

    private static bool DrawSplash(Ui ui, string place, string key, ref Vector2 splash)
    {
        var count = ui.Number(new UiField($"{place}数量") { Id = $"splash.{key}.count", Tooltip = $"雨在{place}溅起多少水珠，1 = 粒子文件里的样子（rain.splash_{key} 的第一个数）" }, ref splash.X, 1f, new UiRange(0f, RainSettings.MaxSplash));
        ui.Anchor($"weather.splash_{key}_count");
        var size = ui.Number(new UiField($"{place}大小") { Id = $"splash.{key}.size", Tooltip = $"水珠有多大，1 = 粒子文件里的样子（rain.splash_{key} 的第二个数）" }, ref splash.Y, 1f, new UiRange(RainSettings.MinSplashSize, RainSettings.MaxSplashSize));
        ui.Anchor($"weather.splash_{key}_size");
        return count.Changed || size.Changed;
    }

    /// <summary>What people call this much rain; 暴雨 only in a scene with a storm.</summary>
    internal static string RainName(float rain, float stormStart)
    {
        if (stormStart < 1f && rain > stormStart)
            return "暴雨";
        var share = rain / stormStart;
        if (share < 0.34f)
            return "小雨";
        return share < 0.67f ? "中雨" : "大雨";
    }

    private void DrawDay(Ui ui)
    {
        ui.Space();
        ui.Line();
        var hour = Hour;
        if (ui.Number(new UiField("时间") { Tooltip = "一天里的时刻 0..24（day.hour）" }, ref hour, null, new UiRange(0f, DayTimes.Hours, " 点", 1)).Changed)
            _askedHour = hour;
        ui.Anchor("weather.hour");
        var held = IsDayHeld;
        if (ui.Toggle(new UiField("停住") { Tooltip = "时间不再往前走" }, ref held).Changed)
            IsDayHeld = held;
        ui.Anchor("weather.hold");
        ui.Muted($"{(int)Hour % 24:00}:{(int)(Hour * 60f) % 60:00}，夜晚 {Night * 100f:0}%");
    }

    private void DrawProfiles(Ui ui)
    {
        if (_set is not { } set || set.Profiles.Count == 0)
            return;
        ui.Space();
        ui.Line();
        ui.Muted("大气档案的比例，只改画面");
        var weights = Weights ?? Shares;
        for (var i = 0; i < _shares.Length; i++)
        {
            if (!HasShare(set, i))
                continue;
            var share = weights[i];
            if (ui.Number(_shares[i], ref share, null, new UiRange(0f, 1f)).Changed)
                Weights = Moved(set, weights, i, share);
            ui.Anchor(_shares[i].Id!);
        }
        if (Weights == null)
            return;
        if (ui.Notice(UiTone.Warning, "没有按天气和时间显示", "恢复"))
            Weights = null;
        ui.Anchor("weather.follow");
    }

    private static bool HasShare(AtmosphereSet set, int weather) => weather == 0 || set.ProfileOf(AtmosphereSet.Weathers[weather]) != null;

    /// <summary>One share set to <paramref name="value"/>, the others in their proportion so that all are 1 together.</summary>
    internal static Vector4 Moved(AtmosphereSet set, Vector4 weights, int weather, float value)
    {
        value = Math.Clamp(value, 0f, 1f);
        var rest = Vector4.Dot(weights, Vector4.One) - weights[weather];
        if (rest > 1e-4f)
        {
            var result = weights * ((1f - value) / rest);
            result[weather] = value;
            return result;
        }
        // It was alone: the first other one takes what it gives up.
        var other = 0;
        while (other == weather || !HasShare(set, other))
        {
            if (++other == AtmosphereSet.MaxProfiles)
            {
                value = 1f;
                other = weather;
                break;
            }
        }
        var pair = Vector4.Zero;
        pair[other] = 1f - value;
        pair[weather] = value;
        return pair;
    }
}
