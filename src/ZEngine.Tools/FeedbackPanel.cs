using System.Globalization;
using System.Numerics;
using ZEngine.Tools.Kit;

namespace ZEngine.Tools;

/// <summary>
/// What the feedback panel shows about the entry that was just saved. Plain values: the tools do not know the simulation.
/// </summary>
/// <param name="Directory">Entry folder, full path.</param>
/// <param name="Commit">Full commit hash, or <c>unknown</c> when git gave none.</param>
/// <param name="ScreenshotPixels">Tightly packed RGBA8 of the saved screenshot (top row first), null when there is none. Only read while the panel opens.</param>
public sealed record FeedbackPanelData(string Directory, long Tick, Vector3 Position, string Commit, bool CommitDirty, int ScreenshotWidth, int ScreenshotHeight, byte[]? ScreenshotPixels);

/// <summary>
/// 试玩反馈面板 (<c>引擎内表现设计.md</c> 第 1 条): a modal shown right after an entry was saved, while the host pauses the
/// simulation. Design brief: the author saw something while playing and wants to say what in one sentence, then play
/// on. So the note field is the only control and has the focus; the screenshot on the left confirms what was captured;
/// tick, position and commit are grey secondary text under the field; the amber dot shows only on a dirty tree. Enter
/// hands the note to the host (which writes the <c>feedback.note</c> line) and closes; Esc or the title bar's close
/// button closes and leaves the placeholder. The entry is on disk either way, which the title says. The panel sits at
/// the bottom of the view and the frozen frame behind is only dimmed a little, so what is being described stays visible.
/// </summary>
internal sealed class FeedbackPanel
{
    public const string DirtyTooltip = "回放只保证在这份未提交的代码上重现";

    private const string Hint = "回车 保存    Esc 关闭，备注留 (待填)";
    private const string UnknownCommit = "unknown";
    private const int ShortCommitLength = 7;
    private const int NoteBytes = 512;
    private const float ThumbnailWidth = 240f;
    private const float ThumbnailHeight = 180f;
    private const float PlaceholderHeight = 135f;
    private const float NoteWidth = 360f;
    private const float MinNoteWidth = 220f;
    private const float BottomMargin = 24f;

    private readonly ImGuiRenderer _renderer;
    private readonly List<UiImage> _staleImages = [];
    private readonly UiInput _note = new(NoteBytes);
    private FeedbackPanelData? _data;
    private Func<string, string?>? _save;
    private UiImage? _image;
    private Vector2 _imageSize;
    private string _title = "";
    private string _details = "";
    private string _commit = "";
    private string? _error;
    private bool _openRequested;
    private bool _focusNote;

    public FeedbackPanel(ImGuiRenderer renderer)
    {
        _renderer = renderer;
    }

    public bool IsOpen => _data != null;

    /// <param name="save">Writes the typed note; returns null, or the error to show (the panel then stays open).</param>
    public void Open(Ui ui, FeedbackPanelData data, Func<string, string?> save)
    {
        Close();
        _data = data;
        _save = save;
        _openRequested = true;
        _focusNote = true;
        _title = $"已记录反馈  {Path.GetFileName(data.Directory)}";
        _details = $"tick {data.Tick}  ·  位置 {Coordinate(data.Position.X)}, {Coordinate(data.Position.Y)}, {Coordinate(data.Position.Z)}";
        _commit = data.Commit == UnknownCommit ? "提交 未知" : $"提交 {data.Commit[..Math.Min(data.Commit.Length, ShortCommitLength)]}";
        _imageSize = new Vector2(ThumbnailWidth, PlaceholderHeight) * ui.Scale;
        if (data.ScreenshotPixels == null)
            return;
        var (width, height) = ImageScale.Fit(data.ScreenshotWidth, data.ScreenshotHeight, ThumbnailWidth * ui.Scale, ThumbnailHeight * ui.Scale);
        _image = _renderer.CreateImage(width, height, ImageScale.Downscale(data.ScreenshotPixels, data.ScreenshotWidth, data.ScreenshotHeight, width, height));
        _imageSize = new Vector2(width, height);
    }

    /// <summary>Frees thumbnails of closed panels; call at the start of a frame, when no draw list refers to them anymore.</summary>
    public void ReleaseClosedImages()
    {
        foreach (var image in _staleImages)
            _renderer.DestroyImage(image);
        _staleImages.Clear();
    }

    public void Draw(Ui ui)
    {
        if (_data is not { } data)
            return;
        if (_openRequested)
            ui.OpenModal("feedback");
        _openRequested = false;
        var open = true;
        var close = false;
        using (var panel = ui.Modal("feedback", _title, ref open, new UiPlacement(UiAnchor.BottomCenter, 0f, 0f, new Vector2(0f, BottomMargin))))
        {
            if (panel.Visible)
                close = DrawContents(ui, data);
            if (close)
                ui.CloseModal();
        }
        // Closed by Enter or Esc, or by the title bar's close button.
        if (close || !open)
            Close();
    }

    /// <summary>Returns true when the panel should close.</summary>
    private bool DrawContents(Ui ui, FeedbackPanelData data)
    {
        // A narrow window shrinks the note column first; the thumbnail keeps its size.
        var room = ui.ViewSize.X - _imageSize.X - 6f * ui.Gap(UiSpace.Md);
        var noteWidth = Math.Clamp(room, ui.Points(MinNoteWidth), ui.Points(NoteWidth));
        var top = ui.RowTop;
        DrawThumbnail(ui, data);
        ui.SameRow(UiSpace.Md);
        using (ui.Block())
        {
            ui.Input("##note", _note, "一句话备注", noteWidth, _focusNote);
            _focusNote = ui.Appearing;
            ui.Anchor("feedback.note");
            ui.Wrapped(_details, UiTone.Muted, noteWidth);
            DrawCommit(ui, data);
            if (_error != null)
                ui.Wrapped(_error, UiTone.Error, noteWidth);
            // The key hints sit on the thumbnail's bottom edge unless the lines above already reach further down.
            ui.RowTop = MathF.Max(ui.RowTop, top + _imageSize.Y - Ui.WrappedHeight(Hint, noteWidth));
            ui.Wrapped(Hint, UiTone.Muted, noteWidth);
        }
        return ui.EscapePressed || (ui.EnterPressed && Submit());
    }

    public void Close()
    {
        if (_image is { } image)
            _staleImages.Add(image);
        _image = null;
        _data = null;
        _save = null;
        _note.Set("");
        _error = null;
        _openRequested = false;
    }

    /// <summary>Enter: an empty note closes like Esc; otherwise the host writes it. Returns true when the panel should close.</summary>
    private bool Submit()
    {
        if (string.IsNullOrWhiteSpace(_note.Text))
            return true;
        var error = _save!(_note.Text);
        if (error == null)
            return true;
        _error = $"备注没有写入：{error}";
        _focusNote = true;
        return false;
    }

    /// <summary>Two decimals, without the minus sign of a rounded-away negative.</summary>
    internal static string Coordinate(float value)
    {
        var text = value.ToString("0.00", CultureInfo.InvariantCulture);
        return text == "-0.00" ? "0.00" : text;
    }

    private void DrawThumbnail(Ui ui, FeedbackPanelData data)
    {
        if (_image is { } image)
        {
            ui.Image(image, _imageSize);
            ui.Tooltip(data.Directory);
        }
        else
        {
            ui.MissingImage(_imageSize, "无截图");
            ui.Tooltip($"窗口表面不能读回，这条工单没有截图\n{data.Directory}");
        }
        ui.Anchor("feedback.screenshot");
    }

    private void DrawCommit(Ui ui, FeedbackPanelData data)
    {
        var known = data.Commit != UnknownCommit;
        ui.Muted(_commit);
        if (known)
            ui.Tooltip(data.Commit);
        if (!data.CommitDirty)
            return;
        ui.SameRow();
        if (known)
            ui.Dot(UiTone.Warning, DirtyTooltip);
        else
            ui.Dot(UiTone.Warning, $"取不到 git 信息，按有未提交改动处理：{DirtyTooltip}");
        ui.Anchor("feedback.dirty");
    }
}
