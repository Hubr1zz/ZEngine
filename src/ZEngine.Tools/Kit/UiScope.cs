using Hexa.NET.ImGui;

namespace ZEngine.Tools.Kit;

/// <summary>
/// An open part of the UI (panel, table, popup, disabled block ...), closed by <c>using</c>. Draw the contents only while
/// <see cref="Visible"/> is true.
/// </summary>
/// <example><code>
/// using var panel = ui.Panel("stats", "统计", ref open, new UiPlacement(UiAnchor.TopRight, 320f, 0f));
/// if (panel.Visible)
///     ui.Muted($"{count} 个");
/// </code></example>
public readonly ref struct UiScope
{
    private readonly Ui? _ui;
    private readonly Kind _kind;

    internal UiScope(Ui ui, Kind kind, bool visible = true)
    {
        _ui = ui;
        _kind = kind;
        Visible = visible;
    }

    internal enum Kind
    {
        Id,
        Disabled,
        Window,
        WrappedWindow,
        Popup,
        Child,
        Table,
        Properties,
        Tooltip,
        Preview,
        Group,
        Menu,
    }

    /// <summary>False while the part is closed, collapsed or scrolled away.</summary>
    public bool Visible { get; }

    public void Dispose()
    {
        if (_ui == null)
            return;
        switch (_kind)
        {
            case Kind.Id:
                ImGui.PopID();
                break;
            case Kind.Disabled:
                ImGui.EndDisabled();
                break;
            case Kind.Window:
                ImGui.End();
                break;
            case Kind.WrappedWindow:
                _ui.EndNoticeWindow(Visible);
                break;
            case Kind.Popup:
                if (Visible)
                    ImGui.EndPopup();
                break;
            case Kind.Child:
                ImGui.EndChild();
                break;
            case Kind.Table:
                if (Visible)
                    ImGui.EndTable();
                break;
            case Kind.Properties:
                _ui.EndProperties(Visible);
                break;
            case Kind.Tooltip:
                _ui.EndTooltip(Visible);
                break;
            case Kind.Preview:
                _ui.EndPreview();
                break;
            case Kind.Menu:
                if (Visible)
                    ImGui.EndMenu();
                break;
            case Kind.Group:
                ImGui.EndGroup();
                break;
        }
    }
}
