using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>Asks for one name: new scene, new prefab, renaming.</summary>
internal sealed class NameDialog
{
    private const string Id = "name";

    private readonly UiInput _input = new();
    private string _title = "";
    private string _hint = "";
    private string _accept = "";
    private Func<string, string?>? _use;
    private string? _error;
    private bool _isOpen;
    private bool _show;

    /// <param name="use">Gets the name; returns null when it worked, else what to tell the person.</param>
    public void Ask(string title, string hint, string initial, string accept, Func<string, string?> use)
    {
        _title = title;
        _hint = hint;
        _accept = accept;
        _use = use;
        _error = null;
        _input.Set(initial);
        _show = true;
        _isOpen = true;
    }

    public void Draw(Ui ui)
    {
        if (!_isOpen)
            return;
        if (_show)
            ui.OpenModal(Id);
        using var dialog = ui.Modal(Id, _title, ref _isOpen, new UiPlacement(UiAnchor.Center, 380f, 0f));
        if (!dialog.Visible)
            return;
        ui.Input("##name", _input, "小写字母、数字和下划线", focus: _show);
        ui.Anchor("name.input");
        _show = false;
        if (_error != null)
            ui.Notice(UiTone.Error, _error);
        else if (_hint.Length > 0)
            ui.Wrapped(_hint, UiTone.Muted);
        ui.Space();
        var accepted = ui.Button(_accept, UiButtonKind.Primary) || ui.EnterPressed;
        ui.Anchor("name.ok");
        ui.SameRow();
        var cancelled = ui.Button("取消") || ui.CancelPressed;
        if (accepted && !cancelled)
            _error = _use!(_input.Text.Trim());
        if (!cancelled && (!accepted || _error != null))
            return;
        ui.CloseModal();
        _isOpen = false;
    }
}
