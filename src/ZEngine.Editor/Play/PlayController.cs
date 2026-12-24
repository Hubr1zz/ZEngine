using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Platform;
using ZEngine.Render;
using ZEngine.Tools;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>
/// Play, pause, step and stop. Starting takes a snapshot of the scene and the parameters; stopping asks which of the changes
/// made meanwhile stay (引擎内表现设计.md 第 22 条). What the simulation did is gone in any case.
/// </summary>
internal sealed class PlayController
{
    private const string DialogId = "keep";

    /// <summary>One line of the dialog.</summary>
    private sealed class Row(string name, string before, string after, PlayChange? scene, TuningSource? source)
    {
        public readonly string Name = name;
        public readonly string Before = before;
        public readonly string After = after;
        public readonly PlayChange? Scene = scene;
        public readonly TuningSource? Source = source;
        public bool Keep;
    }

    private readonly EditorApp _app;
    private readonly List<(TuningSource Source, Dictionary<string, ParamEntry> Values)> _params = [];
    private readonly List<Row> _sceneRows = [];
    private readonly List<Row> _paramRows = [];
    private PlaySnapshot? _snapshot;
    private IPlaySession? _session;
    private string _failure = "";
    private bool _asking;
    private bool _show;
    private bool _pausedBefore;

    public PlayController(EditorApp app)
    {
        _app = app;
    }

    public IPlaySession? Session => _session;

    public bool IsPaused => _session is { Paused: true };

    public void Toggle()
    {
        if (_session == null)
            Start();
        else
            AskStop();
    }

    public void TogglePause()
    {
        if (_session != null)
            _session.Paused = !_session.Paused;
    }

    /// <summary>One tick; pauses first when it runs.</summary>
    public void Step()
    {
        if (_session == null)
            return;
        _session.Paused = true;
        try
        {
            _session.Step();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Fail(e);
        }
    }

    private void Start()
    {
        var document = _app.Editor.Document;
        _app.Editor.Commit();
        if (document.IsInGesture)
            return;
        // The game runs the scene, not the prefab that happens to be open.
        _app.Return(0);
        try
        {
            _session = _app.Editor.Host.StartPlay(document.Composed, document.World);
        }
        catch (Exception e) when (SceneView.IsContentError(e))
        {
            _app.Editor.Say($"试玩开不起来：{e.Message}", isProblem: true);
            return;
        }
        _failure = "";
        _snapshot = new PlaySnapshot(document);
        _params.Clear();
        foreach (var source in _app.Tools.TuningSources)
            _params.Add((source, source.Entries.Select(source.Current).ToDictionary(entry => entry.Key, StringComparer.Ordinal)));
        _app.Editor.IsPlaying = true;
        _app.Editor.Play = new PlayView(_session);
        _app.Tools.TuningLocked = "试玩中不能保存，先停止（F5）";
        try
        {
            _app.ShowPlay();
        }
        catch (Exception e) when (SceneView.IsContentError(e))
        {
            _snapshot.Finish([]);
            Close();
            _app.Editor.Say($"试玩开不起来：{e.Message}", isProblem: true);
        }
    }

    /// <summary>Stops at once when nothing was changed, else opens the dialog.</summary>
    private void AskStop()
    {
        _app.Editor.Commit();
        if (_app.Editor.Document.IsInGesture)
            return;
        CollectRows();
        if (_sceneRows.Count + _paramRows.Count == 0)
        {
            Finish();
            return;
        }
        _pausedBefore = _session!.Paused;
        _session.Paused = true;
        _asking = true;
        _show = true;
    }

    private void CollectRows()
    {
        _sceneRows.Clear();
        foreach (var change in _snapshot!.Changes())
            _sceneRows.Add(RowOf(change));
        _paramRows.Clear();
        foreach (var (source, values) in _params)
        {
            foreach (var entry in source.Entries.Select(source.Current))
            {
                if (values.TryGetValue(entry.Key, out var before) && before.Value != entry.Value)
                    _paramRows.Add(new Row(entry.Key, before.Value, entry.Value, null, source));
            }
        }
    }

    private static Row RowOf(PlayChange change)
    {
        var name = SceneNames.NameOf(change.Entity);
        if (change.IsComponent)
            return new Row($"{name}.{change.Key}", "", change.Before == null ? "新增的组件" : "删掉的组件", change, null);
        if (change.Key.Length > 0)
            return new Row($"{name}.{change.Key}", change.Before ?? "（没有）", change.After ?? "（没有）", change, null);
        if (change.Before == null)
            return new Row(name, "", "新增的物体", change, null);
        return new Row(name, "", change.After == null ? "删掉的物体" : "和预制体断开的物体", change, null);
    }

    private void Finish()
    {
        if (!_snapshot!.Finish([.. _sceneRows.Where(row => row.Keep).Select(row => row.Scene!)]))
            return;
        foreach (var row in _paramRows.Where(row => !row.Keep))
            TakeBack(row);
        Close();
    }

    /// <summary>Ends the game at once because it cannot be drawn any more; what was edited meanwhile stays.</summary>
    public void Abort(Exception e)
    {
        Close();
        _app.Editor.Say($"试玩已停止：{e.Message}", isProblem: true);
    }

    private void Close()
    {
        _asking = false;
        _snapshot = null;
        var session = _session!;
        _session = null;
        _app.Editor.IsPlaying = false;
        _app.Editor.Play = null;
        _app.Tools.TuningLocked = null;
        // A streamed picture reads from the session, so it goes first.
        _app.ShowEdit();
        session.Dispose();
    }

    // Back to what the 调参 panel showed at the start, which may itself have been an unsaved edit.
    private void TakeBack(Row row)
    {
        var source = row.Source!;
        // The file can change while the dialog is open (an outside edit is re-read): a key that is gone has nothing to take back.
        var saved = _params.FindIndex(known => known.Source == source);
        if (saved < 0 || !_params[saved].Values.TryGetValue(row.Name, out var before) || !source.Entries.Any(entry => entry.Key == row.Name))
            return;
        var inFile = source.Entries.First(entry => entry.Key == row.Name);
        if (inFile.Value == before.Value && inFile.Tuned == before.Tuned)
        {
            source.Discard(row.Name);
            return;
        }
        source.SetValue(row.Name, before.Value);
        source.SetTuned(row.Name, before.Tuned);
    }

    /// <summary>Runs the game's ticks of this frame; returns the camera to draw with. <paramref name="camera"/> is the editor's.</summary>
    public CameraPose Update(Input input, CameraPose camera, PlayPicture picture, double deltaSeconds)
    {
        if (_session == null)
            return camera;
        try
        {
            _session.Update(input, camera, picture, deltaSeconds);
            var view = _session.View(camera, deltaSeconds);
            // "退出游戏" in the game's menu.
            if (!_asking && _session.TakeEndRequest())
                AskStop();
            return view;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Fail(e);
            return camera;
        }
    }

    // A mistake in the game must not take unsaved edits with it.
    private void Fail(Exception e)
    {
        _session!.Paused = true;
        if (e.Message == _failure)
            return;
        _failure = e.Message;
        Console.Error.WriteLine(e);
        _app.Editor.Say($"游戏出错，已暂停：{e.Message}", isProblem: true);
    }

    // ---- UI ---------------------------------------------------------------------------------------------------

    /// <summary>The three buttons in the middle of the top bar.</summary>
    public void DrawButtons(Ui ui)
    {
        var playing = _session != null;
        if (ui.IconButton(playing ? UiIcon.Stop : UiIcon.Play, playing ? "停止（F5）" : "播放（F5）", playing, kind: UiButtonKind.Secondary))
            Toggle();
        ui.Anchor("play.toggle");
        using (ui.Disabled(!playing))
        {
            ui.SameRow(UiSpace.Xs);
            if (ui.IconButton(UiIcon.Pause, "暂停（F6）", IsPaused, kind: UiButtonKind.Secondary))
                TogglePause();
            ui.Anchor("play.pause");
            ui.SameRow(UiSpace.Xs);
            if (ui.IconButton(UiIcon.Step, "单步一拍（F7）", kind: UiButtonKind.Secondary))
                Step();
            ui.Anchor("play.step");
        }
    }

    public static float ButtonsWidth(Ui ui) => 3f * ui.FieldHeight + 2f * ui.Gap(UiSpace.Xs);

    public void DrawDialog(Ui ui)
    {
        if (!_asking)
            return;
        if (_show)
            ui.OpenModal(DialogId);
        _show = false;
        var open = true;
        using var dialog = ui.Modal(DialogId, "保留试玩中的改动？", ref open, new UiPlacement(UiAnchor.Center, 620f, 0f));
        if (!dialog.Visible || !open || ui.CancelPressed)
        {
            // Closing the question is neither answer: the game goes on.
            if (dialog.Visible)
                ui.CloseModal();
            _asking = false;
            _session!.Paused = _pausedBefore;
            return;
        }
        ui.Muted("勾选的留在场景和参数里（还要保存），其余回到试玩前");
        ui.Space();
        using (var list = ui.Scroll("##changes", Math.Clamp(30f * (_sceneRows.Count + _paramRows.Count) + 70f, 110f, 380f)))
        {
            if (list.Visible)
            {
                DrawRows(ui, "场景", _sceneRows);
                DrawRows(ui, "参数", _paramRows);
            }
        }
        ui.Space();
        var kept = Kept(_sceneRows) + Kept(_paramRows);
        using (ui.Disabled(kept == 0))
        {
            if (ui.Button(kept == 0 ? "保留所选" : $"保留所选 {kept} 项", UiButtonKind.Primary))
                Close(ui);
        }
        ui.Anchor("keep.selected");
        ui.SameRow();
        if (ui.Button("全部丢弃"))
        {
            _sceneRows.ForEach(row => row.Keep = false);
            _paramRows.ForEach(row => row.Keep = false);
            Close(ui);
        }
        ui.Anchor("keep.none");
    }

    private void Close(Ui ui)
    {
        ui.CloseModal();
        Finish();
        // Refused: the message says why, and the question stays open.
        _show = _asking;
    }

    private static void DrawRows(Ui ui, string title, List<Row> rows)
    {
        if (rows.Count == 0)
            return;
        ui.Heading(title);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            using var scope = ui.Scope($"{title}{i}");
            ui.Check(row.Name, ref row.Keep);
            ui.Anchor(Names.Field("keep." + row.Name));
            ui.SameRow(UiSpace.Lg);
            ui.AlignToFields();
            if (row.Before.Length > 0)
                ui.Muted($"{row.Before} →");
            else
                ui.Muted("");
            ui.SameRow(UiSpace.Xs);
            ui.AlignToFields();
            ui.Clipped(row.After);
        }
        ui.Space();
    }

    private static int Kept(List<Row> rows)
    {
        var count = 0;
        foreach (var row in rows)
        {
            if (row.Keep)
                count++;
        }
        return count;
    }
}
