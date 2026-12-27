using System.Numerics;
using System.Runtime.InteropServices;
using Hexa.NET.ImGui;

namespace ZEngine.Tools.Kit;

/// <summary>The editor's frame: a bar across the top, panels that dock left, right and below, and the picture in the middle; keys for shortcuts.</summary>
public sealed unsafe partial class Ui
{
    private readonly uint[] _dockNodes = new uint[4];
    private readonly Dictionary<string, UiDockSide> _docked = new(StringComparer.Ordinal);
    private bool _layoutWanted;
    private float _barHeight;

    /// <summary>Lets panels dock. <paramref name="layout"/> is the text of <see cref="TakeLayout"/> from an earlier run; null = the standard layout.</summary>
    internal void EnableDocking(string? layout)
    {
        var io = ImGui.GetIO();
        io.ConfigFlags |= ImGuiConfigFlags.DockingEnable;
        io.ConfigWindowsMoveFromTitleBarOnly = true;
        _layoutWanted = layout == null;
        if (layout == null)
            return;
        UiText text = layout;
        ImGui.LoadIniSettingsFromMemory(text.Pointer, (nuint)text.Length);
    }

    /// <summary>The panel layout as text when the human changed it since the last call, else null.</summary>
    internal string? TakeLayout()
    {
        var io = ImGui.GetIO();
        if (!io.WantSaveIniSettings)
            return null;
        io.WantSaveIniSettings = false;
        nuint length = 0;
        var text = ImGui.SaveIniSettingsToMemory(&length);
        return Marshal.PtrToStringUTF8((nint)text, (int)length);
    }

    /// <summary>Puts every panel back to where it first appeared.</summary>
    public void ResetLayout() => _layoutWanted = true;

    /// <summary>The bar across the top of the view for the main controls, one row high.</summary>
    public UiScope TopBar()
    {
        var viewport = ImGui.GetMainViewport();
        _barHeight = ImGui.GetFrameHeight() + 2f * Gap(UiSpace.Xs);
        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(viewport.Size with { Y = _barHeight });
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(Gap(UiSpace.Sm), Gap(UiSpace.Xs)));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, Vector2.One);
        var visible = ImGui.Begin("##topbar"u8, ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar(4);
        return new UiScope(this, UiScope.Kind.Window, visible);
    }

    /// <summary>Continues the row so that <paramref name="width"/> pixels of widgets sit in the middle of the panel, but not over what is there already.</summary>
    public void SameRowCentered(float width)
    {
        ImGui.SameLine(0f, Gap(UiSpace.Lg));
        ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), MathF.Round((ImGui.GetWindowWidth() - width) * 0.5f)));
    }

    /// <summary>Continues the row so that <paramref name="width"/> pixels of widgets end at the right edge, but not over what is there already.</summary>
    public void SameRowRight(float width)
    {
        ImGui.SameLine(0f, Gap(UiSpace.Sm));
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(ImGui.GetContentRegionAvail().X - width, 0f));
    }

    /// <summary>Width in pixels of a text in the normal font.</summary>
    public float WidthOf(UiText text) => Measure(text).X;

    /// <summary>Width in pixels of a <see cref="Button"/> with this label.</summary>
    public float ButtonWidth(UiText label, bool icon = false) => Measure(label).X + 2f * ImGui.GetStyle().FramePadding.X + (icon ? Points(IconPoints) + Gap(UiSpace.Xs) : 0f);

    /// <summary>Height in pixels of buttons and fields; also the width of an <see cref="IconButton"/>.</summary>
    public float FieldHeight => ImGui.GetFrameHeight();

    /// <summary>The area below <see cref="TopBar"/> that panels dock in; call before drawing them.</summary>
    public void DockArea()
    {
        // Behind another tab the viewport draws nothing and must not keep the mouse or the keys.
        ViewportHasMouse = false;
        ViewportHasKeys = false;
        var viewport = ImGui.GetMainViewport();
        var size = Vector2.Max(viewport.Size - new Vector2(0f, _barHeight), Vector2.One);
        ImGui.SetNextWindowPos(viewport.Pos + new Vector2(0f, _barHeight));
        ImGui.SetNextWindowSize(size);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.Begin("##dockhost"u8, ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoBackground);
        ImGui.PopStyleVar(3);
        var id = ImGui.GetID("##dock"u8);
        // One frame late, so that every panel has told where it belongs.
        if (_layoutWanted && _docked.Count > 0)
            BuildLayout(id, size);
        ImGui.DockSpace(id, Vector2.Zero, (ImGuiDockNodeFlags)(ImGuiDockNodeFlagsPrivate.NoWindowMenuButton | ImGuiDockNodeFlagsPrivate.NoCloseButton));
        ImGui.End();
    }

    private void BuildLayout(uint id, Vector2 size)
    {
        _layoutWanted = false;
        ImGuiP.DockBuilderRemoveNode(id);
        ImGuiP.DockBuilderAddNode(id, (ImGuiDockNodeFlags)ImGuiDockNodeFlagsPrivate.Space);
        ImGuiP.DockBuilderSetNodeSize(id, size);
        uint left;
        uint right;
        uint bottom;
        uint rest;
        uint center;
        ImGuiP.DockBuilderSplitNode(id, ImGuiDir.Left, Share(250f, size.X), &left, &rest);
        ImGuiP.DockBuilderSplitNode(rest, ImGuiDir.Right, Share(350f, size.X - Points(250f)), &right, &center);
        ImGuiP.DockBuilderSplitNode(center, ImGuiDir.Down, Share(230f, size.Y), &bottom, &center);
        _dockNodes[(int)UiDockSide.Left] = left;
        _dockNodes[(int)UiDockSide.Right] = right;
        _dockNodes[(int)UiDockSide.Bottom] = bottom;
        _dockNodes[(int)UiDockSide.Center] = center;
        foreach (var (name, side) in _docked)
            Dock(name, side);
        ImGuiP.DockBuilderFinish(id);
    }

    private void Dock(string name, UiDockSide side)
    {
        UiText window = $"###{name}";
        ImGuiP.DockBuilderDockWindow(window.Pointer, _dockNodes[(int)side]);
    }

    /// <summary>For a panel a saved layout does not know yet: a tab next to one of the same side instead of a window over the picture.</summary>
    private void DockBesideNeighbor(string id, UiDockSide side)
    {
        foreach (var (name, other) in _docked)
        {
            if (other != side || name == id)
                continue;
            UiText window = $"###{name}";
            var neighbor = ImGuiP.FindWindowByName(window.Pointer);
            if (neighbor.Handle == null || neighbor.DockId == 0)
                continue;
            ImGui.SetNextWindowDockID(neighbor.DockId, ImGuiCond.FirstUseEver);
            return;
        }
    }

    private float Share(float points, float total) => Math.Clamp(Points(points) / MathF.Max(total, 1f), 0.1f, 0.4f);

    /// <summary>
    /// A panel of the editor: docked at <paramref name="side"/> at first, then wherever the human puts it (tabs, other
    /// sides, floating). <paramref name="open"/> turns false when its tab is closed; draws nothing while it is false.
    /// </summary>
    /// <param name="picture">For a <see cref="Viewport"/>: no padding and no scrolling.</param>
    public UiScope DockPanel(string id, UiText title, ref bool open, UiDockSide side, bool picture = false)
    {
        if (_docked.TryAdd(id, side))
        {
            // A panel of an extension that arrives after the layout was built.
            if (_dockNodes[(int)side] != 0)
                Dock(id, side);
            else if (!_layoutWanted)
                DockBesideNeighbor(id, side);
        }
        if (!open)
            return default;
        ImGui.SetNextWindowSize(new Vector2(Points(360f), Points(420f)), ImGuiCond.FirstUseEver);
        var flags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoFocusOnAppearing;
        if (picture)
        {
            flags |= ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        }
        UiText name = $"{title}###{id}";
        var visible = ImGui.Begin(name.Pointer, ref open, flags);
        if (picture)
            ImGui.PopStyleVar();
        return new UiScope(this, UiScope.Kind.Window, visible);
    }

    /// <summary>Brings the tab of a docked panel to the front.</summary>
    public void FocusPanel(string id)
    {
        UiText name = $"###{id}";
        ImGui.SetWindowFocus(name.Pointer);
    }

    /// <summary>True while the panel being drawn, or a part of it, was used last: shortcuts go to it.</summary>
    public bool PanelFocused => ImGui.IsWindowFocused(ImGuiFocusedFlags.ChildWindows);

    // ---- keys ------------------------------------------------------------------------------------------------

    /// <summary>True in the frame in which a key went down with exactly these modifiers; never while text is typed or a menu or dialog is open.</summary>
    public bool Pressed(UiKey key, bool ctrl = false, bool shift = false)
    {
        var io = ImGui.GetIO();
        return !io.WantTextInput && !PopupOpen && io.KeyCtrl == ctrl && io.KeyShift == shift && !io.KeyAlt && ImGui.IsKeyPressed(Map(key), key is UiKey.Up or UiKey.Down);
    }

    /// <summary>Enter, for the main button of a dialog.</summary>
    public bool EnterPressed => ImGui.IsKeyPressed(ImGuiKey.Enter, false) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false);

    /// <summary>Esc, for closing a dialog.</summary>
    public bool CancelPressed => EscapePressed;

    public bool CtrlHeld => ImGui.GetIO().KeyCtrl;

    public bool ShiftHeld => ImGui.GetIO().KeyShift;

    /// <summary>True while the human drags or types in any widget: wait for the end before expensive work.</summary>
    public bool WidgetActive => ImGui.IsAnyItemActive();

    /// <summary>Text on the system clipboard; empty when there is none. Reading it allocates: not every frame.</summary>
    public string Clipboard
    {
        get => ImGui.GetClipboardTextS() ?? "";
        set
        {
            UiText copy = value;
            ImGui.SetClipboardText(copy.Pointer);
        }
    }

    private static ImGuiKey Map(UiKey key) => key switch
    {
        <= UiKey.Z => MapLetter(key),
        UiKey.Delete => ImGuiKey.Delete,
        UiKey.Enter => ImGuiKey.Enter,
        UiKey.Escape => ImGuiKey.Escape,
        UiKey.Up => ImGuiKey.UpArrow,
        UiKey.Down => ImGuiKey.DownArrow,
        UiKey.F2 => ImGuiKey.F2,
        UiKey.F5 => ImGuiKey.F5,
        UiKey.F6 => ImGuiKey.F6,
        _ => ImGuiKey.F7,
    };

    private static ImGuiKey MapLetter(UiKey key) => key switch
    {
        UiKey.A => ImGuiKey.A,
        UiKey.C => ImGuiKey.C,
        UiKey.D => ImGuiKey.D,
        UiKey.E => ImGuiKey.E,
        UiKey.F => ImGuiKey.F,
        UiKey.G => ImGuiKey.G,
        UiKey.L => ImGuiKey.L,
        UiKey.N => ImGuiKey.N,
        UiKey.O => ImGuiKey.O,
        UiKey.Q => ImGuiKey.Q,
        UiKey.R => ImGuiKey.R,
        UiKey.S => ImGuiKey.S,
        UiKey.V => ImGuiKey.V,
        UiKey.W => ImGuiKey.W,
        UiKey.X => ImGuiKey.X,
        UiKey.Y => ImGuiKey.Y,
        _ => ImGuiKey.Z,
    };
}
