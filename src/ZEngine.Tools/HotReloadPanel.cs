#if DEBUG
using System.Numerics;
using ZEngine.Core.HotReload;
using ZEngine.Tools.Kit;

namespace ZEngine.Tools;

/// <summary>
/// Hot reload UI (<c>引擎内表现设计.md</c> 第 9 条): a lightning icon at the left of the toolbar (grey, accent, amber, red),
/// a toast at the bottom right (red and amber stay until resolved, a success fades after the theme's notice time) and the
/// record panel.
/// </summary>
internal sealed class HotReloadPanel
{
    private const string ToastAnchor = "hotreload.toast";

    private static readonly TimeSpan GroupWindow = TimeSpan.FromSeconds(1);
    private static readonly UiColumn[] _columns = [new("时间", 76f), new("层", 34f), new("内容"), new("结果", 60f)];

    private readonly HotReloadJournal _journal;
    private readonly string _restartTooltip;
    private readonly string _logName;
    private IReadOnlyList<HotReloadRecord> _failures = [];
    private IReadOnlyList<HotReloadRecord> _reasons = [];
    private string _appliedSummary = "";
    private string _appliedFiles = "";
    private int _version = -1;
    private bool _restartRequested;
    private int? _restartVersion;

    public HotReloadPanel(HotReloadJournal journal, string restartTooltip)
    {
        _journal = journal;
        _restartTooltip = restartTooltip;
        _logName = Path.GetFileName(journal.LogPath);
    }

    /// <summary>Record panel visibility.</summary>
    public bool Open { get; set; }

    /// <summary>True once after 重启并回放 was clicked.</summary>
    public bool TakeRestartRequest()
    {
        var requested = _restartRequested;
        _restartRequested = false;
        return requested;
    }

    /// <summary>Draws the lightning icon (and, when a restart is needed, the restart button) as the first toolbar item.</summary>
    public void DrawToolbarIcon(Ui ui)
    {
        Refresh();
        var status = _journal.Status(DateTime.Now);
        using (ui.Scope("hotreload"))
        {
            if (ui.IconButton(UiIcon.HotReload, default, tone: ToneOf(status)))
                Open = !Open;
        }
        ui.Anchor("hotreload.icon");
        if (!Open && ui.Hovered)
            DrawIconTooltip(ui, status);
        // Also while red: a compile error elsewhere must not hide a pending restart.
        if (_reasons.Count == 0)
            return;
        ui.SameRow();
        DrawRestartButton(ui, UiButtonKind.Attention);
    }

    /// <summary>Draws the toast and, while <see cref="Open"/>, the record panel; call every frame after the toolbar.</summary>
    public void DrawOverlays(Ui ui)
    {
        Refresh();
        var now = DateTime.Now;
        var status = _journal.Status(now);
        if (status == HotReloadStatus.Failed)
            DrawFailedToast(ui);
        else if (status == HotReloadStatus.NeedsRestart)
            DrawRestartToast(ui);
        else
            DrawAppliedToast(ui, now);
        if (Open)
            DrawRecords(ui);
    }

    /// <summary>Takes over the journal's open items and the toast text when something was recorded. The lambdas sit in <see cref="Summarize"/>: their closure would be allocated here every frame.</summary>
    private void Refresh()
    {
        if (_version == _journal.Version)
            return;
        _version = _journal.Version;
        _failures = _journal.Failures;
        _reasons = _journal.RestartReasons;
        if (_journal.LastApplied is { } last)
            Summarize(last);
    }

    private void Summarize(HotReloadRecord last)
    {
        var recent = _journal.Records.Where(record => record.Outcome == HotReloadOutcome.Applied && record.Time <= last.Time && last.Time - record.Time <= GroupWindow).ToList();
        _appliedSummary = string.Join("、", recent.GroupBy(record => record.Kind).Select(group => $"{group.Sum(record => record.Count)} 个{group.Key}"));
        _appliedFiles = recent.Count > 1 ? $"{last.File} 等 {recent.Count} 处" : last.File;
    }

    private static UiTone ToneOf(HotReloadStatus status) => status switch
    {
        HotReloadStatus.Applied => UiTone.Accent,
        HotReloadStatus.NeedsRestart => UiTone.Warning,
        HotReloadStatus.Failed => UiTone.Error,
        _ => UiTone.Muted,
    };

    private void DrawIconTooltip(Ui ui, HotReloadStatus status)
    {
        using var tooltip = ui.TooltipArea();
        if (!tooltip.Visible)
            return;
        if (status == HotReloadStatus.NeedsRestart)
        {
            ui.Text("以下改动无法热应用，需要重启：");
            foreach (var reason in _reasons)
                ui.Text($"{reason.Location}  {reason.Summary}", UiTone.Secondary);
        }
        else if (status == HotReloadStatus.Failed)
        {
            ui.Text("编译或加载失败（继续使用上一个可用版本）：");
            foreach (var failure in _failures)
                ui.Text($"{failure.Location}  {failure.Summary}", UiTone.Secondary);
        }
        else
        {
            ui.Text("热重载：点开查看记录");
            if (_journal.LastApplied is { } last)
                ui.Muted($"上次：{last.Time:HH:mm:ss} {last.Kind} {last.File}");
        }
    }

    private void DrawRestartButton(Ui ui, UiButtonKind kind)
    {
        var waiting = _restartVersion == _journal.Version;
        if (!waiting)
            _restartVersion = null;
        bool clicked;
        using (ui.Disabled(waiting))
            clicked = ui.Button(waiting ? "正在重启…" : "重启并回放", kind, tooltip: _restartTooltip);
        ui.Anchor("hotreload.restart");
        if (!clicked)
            return;
        _restartRequested = true;
        _restartVersion = _journal.Version;
    }

    private void DrawFailedToast(Ui ui)
    {
        if (_failures.Count == 0)
            return;
        var newest = _failures[^1];
        using var toast = ui.Toast("##hotreload.toast", UiTone.Error, interactive: true);
        if (!toast.Visible)
            return;
        if (_failures.Count > 1)
            ui.Text($"编译失败 (+{_failures.Count - 1})", UiTone.Error);
        else
            ui.Text("编译失败", UiTone.Error);
        if (ui.Link(newest.Location, "在外部编辑器中打开") && newest.FullPath != null)
            EditorLauncher.Open(newest.FullPath, newest.Line);
        // The link is the useful click target for automation, so the anchor points at it rather than at the toast.
        ui.Anchor(ToastAnchor);
        ui.Text(newest.Summary);
        ui.Muted("画面继续使用上一个可用版本");
    }

    private void DrawRestartToast(Ui ui)
    {
        if (_reasons.Count == 0)
            return;
        var newest = _reasons[^1];
        using var toast = ui.Toast("##hotreload.toast", UiTone.Warning);
        if (!toast.Visible)
            return;
        ui.Text($"需要重启：{newest.Location}", UiTone.Warning);
        ui.Text(newest.Summary);
        if (_reasons.Count > 1)
            ui.Muted($"另有 {_reasons.Count - 1} 项，悬浮闪电图标查看");
        ui.Muted("点工具栏的「重启并回放」");
        ui.AnchorPanel(ToastAnchor);
    }

    private void DrawAppliedToast(Ui ui, DateTime now)
    {
        if (_journal.LastApplied is not { } last)
            return;
        var opacity = ui.NoticeOpacity((now - last.Time).TotalSeconds);
        if (opacity <= 0f)
            return;
        using var toast = ui.Toast("##hotreload.toast", UiTone.Accent, opacity);
        if (!toast.Visible)
            return;
        ui.Text($"已热重载：{_appliedSummary}", UiTone.Accent);
        ui.Muted(_appliedFiles);
        ui.AnchorPanel(ToastAnchor);
    }

    private void DrawRecords(Ui ui)
    {
        var open = true;
        using (var panel = ui.Panel("hotreload.records", "热重载记录", ref open, new UiPlacement(UiAnchor.TopLeft, 660f, 340f, new Vector2(0f, ToolsHost.BelowToolbar))))
        {
            if (panel.Visible)
                DrawContents(ui);
        }
        Open = open;
    }

    private void DrawContents(Ui ui)
    {
        if (ui.Button("打开日志", icon: UiIcon.OpenFile, tooltip: _journal.LogPath) && File.Exists(_journal.LogPath))
            EditorLauncher.Open(_journal.LogPath, 1);
        ui.SameRow();
        DrawRestartButton(ui, _reasons.Count > 0 ? UiButtonKind.Attention : UiButtonKind.Secondary);
        ui.SameRow();
        ui.AlignToFields();
        ui.Clipped(_logName, UiTone.Muted);
        var records = _journal.Records;
        if (records.Count == 0)
        {
            ui.EmptyState(UiIcon.HotReload, "还没有热重载记录");
            return;
        }
        using var table = ui.Table("##records", _columns);
        if (!table.Visible)
            return;
        for (var index = records.Count - 1; index >= 0; index--)
            DrawRow(ui, records[index], index);
    }

    private static void DrawRow(Ui ui, HotReloadRecord record, int index)
    {
        ui.NextCell();
        ui.Text($"{record.Time:HH:mm:ss}", UiTone.Secondary);
        ui.NextCell();
        ui.Text($"L{(int)record.Layer}", UiTone.Secondary);
        ui.NextCell();
        UiText content = $"{record.Kind}  {record.Location}  {record.Summary}";
        if (string.IsNullOrEmpty(record.Detail))
            ui.Wrapped(content);
        else if (ui.Expander(content, $"row{index}"))
            DrawDetail(ui, record, index);
        ui.NextCell();
        switch (record.Outcome)
        {
            case HotReloadOutcome.Applied:
                ui.Text("成功", UiTone.Success);
                break;
            case HotReloadOutcome.Failed:
                ui.Text("失败", UiTone.Error);
                break;
            case HotReloadOutcome.NeedsRestart:
                ui.Text("需重启", UiTone.Warning);
                break;
            default:
                ui.Muted("信息");
                break;
        }
    }

    private static void DrawDetail(Ui ui, HotReloadRecord record, int index)
    {
        ui.Wrapped(record.Detail, UiTone.Secondary);
        if (record.FullPath == null)
            return;
        using (ui.Scope($"open{index}"))
        {
            if (ui.Button("打开文件", icon: UiIcon.OpenFile))
                EditorLauncher.Open(record.FullPath, record.Line);
        }
    }
}
#endif
