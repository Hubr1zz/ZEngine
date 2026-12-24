using System.Globalization;
using System.Numerics;
using ZEngine.Render;
using ZEngine.Tools.Kit;

namespace ZEngine.Tools;

/// <summary>
/// 大气 panel (引擎内表现设计.md 第 11 条): the atmosphere profiles of the scene at the left, the fields of the chosen one at the
/// right. A change shows at once and is written to the <c>.atmos</c> file when the mouse is let go
/// (<see cref="AtmosphereEdit"/>); 恢复默认 in the menu of a field takes its line out of the file. While the panel is open the
/// picture shows the chosen profile alone, unless that is switched off (<see cref="Weights"/>).
/// </summary>
public sealed class AtmospherePanel
{
    private const float Width = 470f;
    private const float ListWidth = 104f;
    private const string RowKind = "palette.row";
    private const string SkyRowKey = "sky.row";
    private const string AmbientRowKey = "ambient.row";

    private static readonly Group[] _groups =
    [
        new("天空", SkyRowKey,
        [
            new(AtmosphereField.SkyIntensity, "亮度", 0f, 2f, 2, "天空板亮度的倍数，泛光一起变"),
            new(AtmosphereField.SkyFog, "受雾", 0f, 1f, 2, "0 = 不受雾，1 = 和普通表面一样"),
            new(AtmosphereField.SkyFogBias, "板后加雾", 0f, 4f, 2, "天空板后面再加多少雾，以板前雾量的倍数计"),
        ]),
        new("主光", null,
        [
            new(AtmosphereField.SunIntensity, "强度", 0f, 2f, 3, "主光强度的倍数，表面、雾和反弹一起变"),
            new(AtmosphereField.SunAngle, "张角", 0f, 20f, 1, "越大影子边缘越软", "deg"),
        ]),
        new("雾", null,
        [
            new(AtmosphereField.FogDensity, "密度", 0f, 0.1f, 4, "到处一样的雾"),
            new(AtmosphereField.FogHeightDensity, "贴地密度", 0f, 0.2f, 4, "越往高处越薄的那一层"),
            new(AtmosphereField.FogHeightBase, "贴地高度", -10f, 20f, 1, "这个高度以下是满的贴地密度", "m"),
            new(AtmosphereField.FogHeightFalloff, "变薄快慢", 0f, 2f, 2, "越大，往上越快变薄"),
            new(AtmosphereField.FogMax, "雾量上限", 0f, 1f, 2, "再远也不会超过它"),
            new(AtmosphereField.FogAlbedo, "散射率", 0f, 1f, 2, "照到雾上的光有多少散开，其余被吸收"),
            new(AtmosphereField.FogInscatterScale, "散射亮度", 0f, 40f, 2, "光照亮雾的倍数"),
            new(AtmosphereField.FogAmbientScale, "环境光", 0f, 4f, 2, "间接光照亮雾的倍数"),
            new(AtmosphereField.FogPaletteScale, "调色板亮度", 0f, 4f, 2, "雾色查表的亮度倍数"),
            new(AtmosphereField.FogPhaseForward, "向前散射", -0.95f, 0.95f, 2, "迎着光看时有多亮"),
            new(AtmosphereField.FogPhaseBack, "向后散射", -0.95f, 0.95f, 2, "背着光看时有多亮"),
            new(AtmosphereField.FogPhaseMix, "前后比例", 0f, 1f, 2, "1 = 只有向前散射"),
        ]),
        new("间接光", AmbientRowKey, [new(AtmosphereField.ProbeSkyIntensity, "探针天光", 0f, 2f, 2, "天空照进来的间接光的倍数，不用重新烘焙；打开了 light.follow_sky 的灯一起变")]),
        new("泛光", null,
        [
            new(AtmosphereField.BloomThreshold, "起始亮度", 0f, 4f, 2, "比它亮的才泛光"),
            new(AtmosphereField.BloomKnee, "过渡", 0f, 1f, 2, "起始亮度附近有多柔和"),
            new(AtmosphereField.BloomIntensity, "强度", 0f, 1f, 3, "bloom.enabled = 0 时没有效果"),
            new(AtmosphereField.BloomEmissiveGain, "发光体增益", 0f, 8f, 2, "灯和天空板进泛光的倍数"),
        ]),
        new("输出", null,
        [
            new(AtmosphereField.Vignette, "暗角", 0f, 1f, 2, "画面四角压暗多少"),
            new(AtmosphereField.Dither, "抖动", 0f, 4f, 1, "消除色带的噪点，以最小色阶计"),
        ]),
    ];

    private readonly Dictionary<string, AtmosphereEdit> _edits = new(StringComparer.OrdinalIgnoreCase);
    private readonly RowSource _rows = new();
    private readonly UiField[] _fields = new UiField[AtmosphereSet.FieldCount];
    private AtmosphereSource? _source;
    private RenderSettings _settings = new();
    private AtmosphereEdit? _edit;
    private string _weather = "";
    private (AtmosphereEdit? Edit, int Revision) _made;
    private int _seenVersion = -1;
    private UiField _skyRow;
    private UiField _ambientRow;
    private bool _alone = true;

    /// <summary>A number; the bar runs over the usual values, the limits of the file can be wider.</summary>
    private sealed record Row(AtmosphereField Field, string Label, float From, float To, int Decimals, string Hint, string Unit = "");

    private sealed record Group(string Title, string? RowKey, Row[] Rows);

    public bool Open { get; set; }

    /// <summary>The scene has profiles; without them the toolbar shows no 大气 button.</summary>
    public bool Available => _source is { Profiles.Count: > 0 };

    /// <summary>The shares the picture should have while the panel is open, or null.</summary>
    public Vector4? Weights
    {
        get
        {
            if (!Open || !_alone || !Available || _edit == null)
                return null;
            var weights = Vector4.Zero;
            weights[AtmosphereNames.IndexOf(_weather)] = 1f;
            return weights;
        }
    }

    /// <summary>The profiles to edit; <paramref name="settings"/> are the ones they are loaded into.</summary>
    public void Use(AtmosphereSource source, RenderSettings settings)
    {
        (_source, _settings) = (source, settings);
        _edits.Clear();
        _edit = null;
        _seenVersion = -1;
    }

    internal void DrawToolbarButton(Ui ui)
    {
        if (!Available)
            return;
        ui.SameRow();
        if (ui.Button("大气", UiButtonKind.Quiet, UiIcon.Palette, "每种天气的天空、主光、雾和泛光（.atmos 档案）", Open))
            Open = !Open;
        ui.Anchor("toolbar.atmosphere");
    }

    /// <param name="besideRight">Points taken by panels at the right edge of the view.</param>
    /// <param name="top">Points to leave free above: the menu row of the editor.</param>
    internal void Draw(Ui ui, float besideRight, float top)
    {
        if (!Available || !Open)
        {
            _edit?.Commit();
            return;
        }
        Refresh();
        var open = true;
        using (var panel = ui.Panel("atmosphere", "大气", ref open, new UiPlacement(UiAnchor.TopRight, Width, 640f, new Vector2(besideRight, top))))
        {
            if (panel.Visible && _edit != null)
                DrawContents(ui, _edit);
        }
        Open = open;
        if (!ui.WidgetActive)
            _edit?.Commit();
    }

    // Files can come, go and change on disk while the panel is open.
    private void Refresh()
    {
        if (_seenVersion == _source!.Version)
            return;
        _seenVersion = _source.Version;
        foreach (var edit in _edits.Values)
            edit.Reload();
        if (!_source.Profiles.Any(known => known.Profile.Weather == _weather))
            _weather = _source.Profiles[0].Profile.Weather;
        Choose(_weather);
    }

    private void Choose(string weather)
    {
        _edit?.Commit();
        _weather = weather;
        var path = _source!.Profiles.First(known => known.Profile.Weather == weather).Path;
        if (!_edits.TryGetValue(path, out _edit))
            _edits.Add(path, _edit = new AtmosphereEdit(_source, _settings, path));
    }

    private void DrawContents(Ui ui, AtmosphereEdit edit)
    {
        DrawHeader(ui, edit);
        ui.Line();
        using (var list = ui.Side("##profiles", ListWidth))
        {
            if (list.Visible)
                DrawList(ui);
        }
        ui.SameRow();
        using var fields = ui.Scroll("##fields");
        if (fields.Visible)
            DrawFields(ui, _edit!);
    }

    private void DrawHeader(Ui ui, AtmosphereEdit edit)
    {
        ui.Clipped(edit.Path, UiTone.Muted, middle: true);
        ui.Tooltip("改动松手就写进这个文件，带 @tuned");
        if (_source!.Error.Length > 0)
            ui.Notice(UiTone.Error, $"{_source.Error}\n画面还是上一次能用的样子");
        if (edit.Error.Length > 0 && ui.Notice(UiTone.Error, $"没有写进文件：{edit.Error}", "重试"))
            edit.Retry();
        ui.Check("画面只显示这份档案", ref _alone);
        ui.Tooltip("关掉后按当前的天气和时间混合；关上面板也会恢复");
        ui.Anchor("atmosphere.alone");
        ui.SameRow();
        using (ui.Disabled(!edit.CanUndo))
        {
            if (ui.Button("撤销", UiButtonKind.Quiet, UiIcon.Undo, "撤销对这个文件的上一次改动"))
                edit.Undo();
            ui.Anchor("atmosphere.undo");
        }
    }

    private void DrawList(Ui ui)
    {
        var profiles = _source!.Profiles;
        for (var i = 0; i < profiles.Count; i++)
        {
            var (path, profile) = profiles[i];
            var clicked = ui.TreeRow(path, AtmosphereNames.Of(profile.Weather), new UiRowLook(UiIcon.Weather) { Selected = profile.Weather == _weather }).Clicked;
            ui.Anchor(AtmosphereNames.Anchor(profile.Weather));
            if (!clicked)
                continue;
            Choose(profile.Weather);
            return;
        }
    }

    private void DrawFields(Ui ui, AtmosphereEdit edit)
    {
        MakeFields(edit);
        _rows.Use(_source!.Palette);
        foreach (var group in _groups)
        {
            var open = ui.Group(group.Title, defaultOpen: true);
            ui.Anchor(group.Title);
            if (!open)
                continue;
            using var rows = ui.Properties();
            if (!rows.Visible)
                continue;
            if (group.RowKey == SkyRowKey)
                DrawRow(ui, edit, SkyRowKey, _skyRow, Inherited()?.SkyRow ?? MaterialEntry.NoRow);
            else if (group.RowKey == AmbientRowKey)
                DrawRow(ui, edit, AmbientRowKey, _ambientRow, Inherited()?.AmbientRow ?? _settings.AmbientRow);
            foreach (var row in group.Rows)
                DrawNumber(ui, edit, row);
        }
    }

    private void DrawNumber(Ui ui, AtmosphereEdit edit, Row row)
    {
        var number = AtmosphereFile.Fields[(int)row.Field];
        var standard = Inherited()?.Values[(int)row.Field] ?? number.Base(_settings);
        var value = _settings.Atmosphere!.ProfileOf(_weather)?.Values[(int)row.Field] ?? standard;
        // A bar with the usual values; one from the file beyond it stretches the bar.
        var range = new UiRange(MathF.Min(row.From, value), MathF.Max(row.To, value), row.Unit, row.Decimals);
        var result = ui.Number(_fields[(int)row.Field], ref value, standard, range);
        ui.Anchor(number.Key);
        if (result.Reset)
            edit.Set(number.Key, null, false);
        else if (result.Changed)
            edit.Set(number.Key, ParamValueFormat.Format(value, row.Decimals), true);
        else if (result.MarkToggled && edit.TryGet(number.Key, out var entry))
            edit.Set(number.Key, entry.Value, !entry.Tuned);
    }

    private void DrawRow(Ui ui, AtmosphereEdit edit, string key, in UiField field, string inherited)
    {
        var value = edit.TryGet(key, out var entry) ? entry.Value : null;
        var result = ui.Asset(field, ref value, RowKind, _rows, empty: inherited);
        ui.Anchor(key);
        if (result.Changed)
            edit.Set(key, value, true);
        else if (result.MarkToggled && value != null)
            edit.Set(key, value, !entry.Tuned);
    }

    /// <summary>The profile a field of the chosen one comes from when its file leaves it out, before the .params.</summary>
    private AtmosphereProfile? Inherited() => _weather == AtmosphereSet.NightRain ? _settings.Atmosphere!.ProfileOf(AtmosphereSet.Night) : null;

    private void MakeFields(AtmosphereEdit edit)
    {
        if (_made == (edit, edit.Revision))
            return;
        _made = (edit, edit.Revision);
        foreach (var row in _groups.SelectMany(group => group.Rows))
            _fields[(int)row.Field] = Make(edit, AtmosphereFile.Fields[(int)row.Field].Key, row.Label, row.Hint);
        _skyRow = Make(edit, SkyRowKey, "颜色", "天空板的颜色取自调色板的哪一行；none = 用材质自己的颜色");
        _ambientRow = Make(edit, AmbientRowKey, "颜色", "间接光的颜色取自调色板的哪一行；none = 不染色");
    }

    private UiField Make(AtmosphereEdit edit, string key, string label, string hint)
    {
        if (edit.TryGet(key, out var entry))
            return new UiField(label) { Id = key, Tooltip = $"{hint}\n{key}", Mark = entry.Tuned ? UiMark.Tuned : UiMark.Unmarked, ResetLabel = "从档案里删掉这一项" };
        var from = _weather == AtmosphereSet.NightRain ? "沿用夜晚的档案" : "沿用 .params";
        return new UiField(label) { Id = key, Tooltip = $"{hint}\n{key}（档案里没写，{from}）" };
    }

    /// <summary>The rows of the palette as a list to choose from, with their colors from dark to bright.</summary>
    private sealed class RowSource : IAssetSource
    {
        private const int Colors = 6;

        private readonly List<UiAsset> _assets = [];
        private Palette? _palette;

        public void Use(Palette palette)
        {
            if (palette == _palette)
                return;
            _palette = palette;
            _assets.Clear();
            _assets.Add(new UiAsset(MaterialEntry.NoRow, UiIcon.Close));
            foreach (var row in palette.Rows)
                _assets.Add(new UiAsset(row.Name, UiIcon.Palette, Colors: [.. Enumerable.Range(0, Colors).Select(i => new Vector4(row.SampleSrgb(i / (Colors - 1f)), 1f))]));
        }

        public IReadOnlyList<UiAsset> List(string kind) => _assets;

        public bool TryGet(string id, out UiAsset asset)
        {
            foreach (var known in _assets)
            {
                if (known.Id != id)
                    continue;
                asset = known;
                return true;
            }
            asset = default;
            return false;
        }
    }
}

/// <summary>The weathers of <see cref="AtmosphereSet.Weathers"/> as the panels call them.</summary>
internal static class AtmosphereNames
{
    private static readonly string[] _names = ["晴", "雨", "夜", "雨夜"];
    private static readonly string[] _anchors = [.. AtmosphereSet.Weathers.Select(weather => "atmosphere." + weather)];

    public static int IndexOf(string weather)
    {
        for (var i = 0; i < _names.Length; i++)
        {
            if (AtmosphereSet.Weathers[i] == weather)
                return i;
        }
        return 0;
    }

    public static string Of(string weather) => _names[IndexOf(weather)];

    /// <summary>For UI scripts.</summary>
    public static string Anchor(string weather) => _anchors[IndexOf(weather)];

    /// <summary>For example 雨 70% + 夜 30%.</summary>
    public static string Describe(Vector4 weights) => string.Join(" + ", Enumerable.Range(0, _names.Length).Where(i => weights[i] >= 0.005f).Select(i => string.Create(CultureInfo.InvariantCulture, $"{_names[i]} {weights[i] * 100f:0}%")));
}
