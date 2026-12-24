using System.Numerics;
using ZEngine.Core;
using ZEngine.Tools.Kit;

namespace ZEngine.Tools;

/// <summary>
/// 调参面板 (<c>引擎内表现设计.md</c>, "调参面板"). Lists every key of the loaded parameter files grouped by the first key
/// segment (collapsible), with a search box. Numbers get a drag field, color-like triples (key names with color,
/// ambient, tint, albedo) a color field, other triples three drag fields, strings a text field (applied on Enter or
/// when leaving the field). The dot left of each key is the D19 <c>@tuned</c> mark: filled = marked, hollow = not; a
/// click toggles it. Edited keys are amber with a trailing *, until saved with the button or Ctrl+S.
/// </summary>
internal sealed class TuningPanel
{
    /// <summary>Panel width in points.</summary>
    public const float Width = 440f;

    private const double StatusSeconds = 4;

    private static readonly string[] _colorWords = ["color", "colour", "ambient", "tint", "albedo"];

    private readonly List<TuningView> _views = [];
    private readonly TextWriter _log;
    private readonly UiInput _filter = new(128);
    private string _status = "";
    private UiTone _statusTone;
    private double? _statusSince;

    public TuningPanel(TextWriter log)
    {
        _log = log;
    }

    public bool Open { get; set; }

    public IReadOnlyList<TuningSource> Sources => [.. _views.Select(view => view.Source)];

    public bool HasSources => _views.Count > 0;

    /// <summary>Why saving is off now, or null.</summary>
    internal string? LockedReason { get; set; }

    public int EditCount
    {
        get
        {
            var count = 0;
            foreach (var view in _views)
                count += view.Source.EditCount;
            return count;
        }
    }

    public void Add(TuningSource source) => _views.Add(new TuningView(source));

    /// <summary>Sets <paramref name="key"/> in the first source whose file has it; false when none has it.</summary>
    public bool Edit(string key, string value)
    {
        var source = _views.Select(view => view.Source).FirstOrDefault(s => s.Entries.Any(e => e.Key == key));
        if (source == null)
            return false;
        source.SetValue(key, value);
        return true;
    }

    /// <summary>Picks up hot reloads of the files (also while the tools are hidden, so unsaved edits stay applied).</summary>
    public void Poll()
    {
        foreach (var view in _views)
            view.Source.Poll();
    }

    public void SaveAll()
    {
        var lines = 0;
        var missing = new List<string>();
        foreach (var view in _views)
        {
            try
            {
                lines += view.Source.Save(out var skipped);
                missing.AddRange(skipped);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
            {
                SetStatus($"保存失败：{e.Message}", UiTone.Error);
                _log.WriteLine($"tools: save failed: {view.Source.Path}: {e.Message}");
                return;
            }
        }
        if (missing.Count > 0)
            SetStatus($"已保存 {lines} 行；{missing.Count} 个键已不在文件里，未写入：{string.Join(", ", missing)}", UiTone.Warning);
        else
            SetStatus($"已保存 {lines} 行，带 @tuned", UiTone.Success);
        _log.WriteLine($"tools: saved {lines} line(s) with @tuned");
    }

    public void RevertAll()
    {
        foreach (var view in _views)
            view.Source.Revert();
        SetStatus("已还原为文件里的值", UiTone.Success);
    }

    public void Draw(Ui ui)
    {
        if (!Open)
            return;
        var open = true;
        using (var panel = ui.Panel("tuning", "调参", ref open, new UiPlacement(UiAnchor.TopRight, Width, UiPlacement.Full)))
        {
            if (panel.Visible)
                DrawContents(ui);
        }
        Open = open;
    }

    private void DrawContents(Ui ui)
    {
        DrawHeader(ui);
        ui.Input("##filter", _filter, "搜索键名", icon: UiIcon.Search);
        ui.Anchor("tuning.filter");
        ui.Line();
        using var keys = ui.Scroll("##keys");
        if (!keys.Visible)
            return;
        var shown = false;
        foreach (var view in _views)
        {
            if (_views.Count > 1)
                ui.Heading(view.FileName);
            using (ui.Scope(view.Source.Path))
                shown |= DrawSource(ui, view);
        }
        if (shown || _filter.Text.Length == 0)
            return;
        if (ui.EmptyState(UiIcon.Search, $"没有键名包含「{_filter.Text}」", "清除搜索"))
            _filter.Set("");
    }

    private void DrawHeader(Ui ui)
    {
        foreach (var view in _views)
        {
            ui.Clipped(view.FileName, UiTone.Muted);
            ui.Tooltip(view.Source.Path);
            if (view.Source.ChangedOnDiskWhileEdited)
                ui.Notice(UiTone.Warning, "文件已在外部修改；未保存的改动仍在其上生效");
        }
        var edits = EditCount;
        using (ui.Disabled(edits == 0 || LockedReason != null))
        {
            if (ui.Button("保存", edits > 0 ? UiButtonKind.Primary : UiButtonKind.Secondary, UiIcon.Save, LockedReason ?? "把改过的值写回文件并加 @tuned，其余行不变（Ctrl+S）"))
                SaveAll();
            ui.Anchor("tuning.save");
        }
        ui.SameRow();
        using (ui.Disabled(edits == 0))
        {
            if (ui.Button("还原", icon: UiIcon.Undo, tooltip: "丢弃未保存的改动，恢复文件里的值"))
                RevertAll();
            ui.Anchor("tuning.revert");
        }
        ui.SameRow();
        ui.AlignToFields();
        if (edits > 0)
            ui.Text($"{edits} 项未保存", UiTone.Warning);
        else
            ui.Muted("与文件一致");
        DrawStatus(ui);
    }

    private void DrawStatus(Ui ui)
    {
        if (_status.Length == 0)
            return;
        _statusSince ??= ui.Time;
        if (ui.Time - _statusSince < StatusSeconds)
            ui.Notice(_statusTone, _status);
        else
            _status = "";
    }

    /// <summary>Draws the groups with matching keys; false when there are none.</summary>
    private bool DrawSource(Ui ui, TuningView view)
    {
        view.Refresh(_filter.Text);
        foreach (var group in view.Groups)
        {
            UiText summary = $"{group.Rows.Count}";
            if (group.Edited > 0)
                summary = $"{group.Edited} 未保存 / {group.Rows.Count}";
            var tone = group.Edited > 0 ? UiTone.Warning : UiTone.Muted;
            var open = ui.Group(group.Name, summary, tone, forceOpen: _filter.Text.Length > 0);
            ui.Anchor(group.Anchor);
            if (!open)
                continue;
            using var rows = ui.Properties();
            if (!rows.Visible)
                continue;
            foreach (var row in group.Rows)
                DrawRow(ui, view.Source, row);
        }
        return view.Groups.Count > 0;
    }

    private void DrawRow(Ui ui, TuningSource source, TuningRow row)
    {
        var edit = Editor(ui, row, out var value);
        ui.Anchor(row.Anchor);
        if (edit.MarkToggled)
            source.SetTuned(row.Key, row.Field.Mark != UiMark.Tuned);
        if (edit.Reset)
            source.Discard(row.Key);
        else if (edit.Changed && ParamDocument.IsValidValue(value))
            source.SetValue(row.Key, value);
        else if (edit.Changed)
            SetStatus($"{row.Key}：值不能为空，不能含 #，没有应用", UiTone.Warning);
    }

    /// <summary>The field for the value's shape; <paramref name="value"/> is the new text when it changed.</summary>
    private static UiEdit Editor(Ui ui, TuningRow row, out string value)
    {
        value = "";
        var range = UiRange.Free(row.Decimals, row.Speed);
        UiEdit edit;
        switch (row.Kind)
        {
            case TuningKind.Number:
                var number = row.Numbers.X;
                edit = ui.Number(row.Field, ref number, row.FileNumbers.X, range);
                if (edit.Changed)
                    value = ParamValueFormat.Format(number, row.Decimals);
                return edit;
            case TuningKind.Vector:
                var vector = row.Numbers;
                edit = ui.Vector(row.Field, ref vector, row.FileNumbers, range);
                if (edit.Changed)
                    value = FormatTriple(vector, row.Decimals);
                return edit;
            case TuningKind.Color:
                var color = row.Numbers;
                var decimals = Math.Max(row.Decimals, 3);
                edit = ui.Color(row.Field, ref color, row.FileNumbers, decimals);
                if (edit.Changed)
                    value = FormatTriple(color, decimals);
                return edit;
            default:
                var text = row.Text;
                edit = ui.TextLine(row.Field, ref text, row.FileText);
                if (edit.Changed)
                    value = text.Trim();
                return edit;
        }
    }

    private static string FormatTriple(Vector3 value, int decimals) => string.Join(' ', ParamValueFormat.Format(value.X, decimals), ParamValueFormat.Format(value.Y, decimals), ParamValueFormat.Format(value.Z, decimals));

    internal static bool IsColorKey(string key)
    {
        var name = key[(key.LastIndexOf('.') + 1)..];
        return _colorWords.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    private void SetStatus(string text, UiTone tone)
    {
        _status = text;
        _statusTone = tone;
        _statusSince = null;
    }
}
