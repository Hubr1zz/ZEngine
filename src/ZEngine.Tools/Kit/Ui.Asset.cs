using System.Numerics;
using System.Text;
using Hexa.NET.ImGui;

namespace ZEngine.Tools.Kit;

/// <summary>An asset as the kit shows it: its readable id (<c>mesh.lamp_wall</c>), an icon for its type and, if there is one, a thumbnail or a strip of its colors.</summary>
public readonly record struct UiAsset(string Id, UiIcon Icon, UiImage? Thumbnail = null, Vector4[]? Colors = null);

/// <summary>
/// Where <see cref="Ui.Asset"/> gets its assets. The asset panel (MVP phase 6) will implement it over the asset folder; the
/// gallery has a placeholder. Asked every frame while a slot is visible, so answers must come from memory.
/// </summary>
public interface IAssetSource
{
    /// <summary>Assets of a kind (<c>mesh</c>, <c>sound</c> ...), in display order.</summary>
    IReadOnlyList<UiAsset> List(string kind);

    /// <summary>Looks an id up; false when it does not exist (the slot then shows the error state).</summary>
    bool TryGet(string id, out UiAsset asset);
}

/// <summary>The asset reference slot and the drag source that fits it.</summary>
public sealed unsafe partial class Ui
{
    private readonly UiInput _assetFilter = new();
    private string? _pointedAsset;

    /// <summary>
    /// A reference to an asset of <paramref name="kind"/>; null means none. Click to choose from a list with search, drop an
    /// asset on it (<see cref="AssetDragSource"/>), or clear it with the × button.
    /// </summary>
    /// <param name="empty">Grey text while nothing is chosen, e.g. what holds then; default 无.</param>
    public UiEdit Asset(in UiField field, ref string? reference, string kind, IAssetSource source, string? defaultReference = null, string empty = "无")
    {
        var known = default(UiAsset);
        var missing = reference != null && !source.TryGet(reference, out known);
        var row = field;
        if (missing && field.Error == null)
            row = field with { Error = "找不到这个资产，可能已改名或删除" };
        if (!BeginField(row, out var edit))
            return edit;
        var size = new Vector2(ImGui.CalcItemWidth(), ImGui.GetFrameHeight());
        var clearWidth = reference == null ? 0f : size.Y;
        var faceWidth = MathF.Max(size.X - clearWidth, 1f);
        if (ImGui.InvisibleButton("##value"u8, size with { X = faceWidth }))
        {
            _assetFilter.Set("");
            ImGui.OpenPopup("##assets"u8);
        }
        var min = ImGui.GetItemRectMin();
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        var chosen = reference;
        if (AcceptAsset(kind, out var dropped))
            chosen = dropped;
        if (Dragged(AssetDrag) is { } file && Lists(source, kind, file) && DropTarget(AssetDrag, out var path, out _))
            chosen = path;
        var list = ImGui.GetWindowDrawList();
        var radius = ImGui.GetStyle().FrameRounding;
        list.AddRectFilled(min, min + size, ImGui.GetColorU32(ImGuiCol.FrameBg), radius);
        list.AddRect(min, min + size, Color(Theme.Border), radius, ImDrawFlags.None, ThemeStyle.Line(Theme.BorderWidth, Scale));
        AssetFace(min, faceWidth, reference, known, missing, empty);
        FieldFrame(min, min + size, hovered, active);
        if (reference == null)
            Tooltip("点击选择，或把资产拖到这里");
        else
            Tooltip($"{reference}\n点击更换，或把资产拖到这里");
        if (reference != null)
        {
            ImGui.SameLine(0f, 0f);
            if (IconButton(UiIcon.Close, "清空", tone: UiTone.Muted))
                chosen = null;
        }
        ImGui.SetNextWindowPos(new Vector2(min.X, min.Y + size.Y + Gap(UiSpace.Xs)), ImGuiCond.Appearing);
        if (BeginPopup("##assets"))
        {
            _pointedAsset = null;
            ChooseAsset(kind, source, ref chosen);
            edit.Pointed = _pointedAsset;
            ImGui.EndPopup();
        }
        edit.Changed = chosen != reference;
        reference = chosen;
        if (EndField(row, reference, defaultReference != null && defaultReference != reference, ref edit))
            reference = defaultReference;
        return edit;
    }

    /// <summary>Kind for <see cref="DragSource"/> whose value is an asset id; every slot that lists the asset takes it.</summary>
    public const string AssetDrag = "asset";

    private static bool Lists(IAssetSource source, string kind, string id)
    {
        var assets = source.List(kind);
        for (var i = 0; i < assets.Count; i++)
        {
            if (assets[i].Id == id)
                return true;
        }
        return false;
    }

    /// <summary>Lets the widget drawn last be dragged onto asset slots of <paramref name="kind"/>.</summary>
    public void AssetDragSource(string kind, in UiAsset asset)
    {
        // Widgets without an ImGui id (texts, images) can be dragged too.
        if (!ImGui.BeginDragDropSource(ImGuiDragDropFlags.SourceAllowNullId))
            return;
        UiText type = kind;
        UiText id = asset.Id;
        ImGui.SetDragDropPayload(type.Pointer, id.Pointer, (nuint)id.Length);
        Icon(asset.Icon, UiTone.Accent);
        SameRow(UiSpace.Xs);
        Text(id);
        ImGui.EndDragDropSource();
    }

    private static bool AcceptAsset(string kind, out string id)
    {
        id = "";
        if (!ImGui.BeginDragDropTarget())
            return false;
        UiText type = kind;
        var payload = ImGui.AcceptDragDropPayload(type.Pointer);
        if (payload.Handle != null && payload.DataSize > 0)
            id = Encoding.UTF8.GetString((byte*)payload.Data, payload.DataSize);
        ImGui.EndDragDropTarget();
        return id.Length > 0;
    }

    private void AssetFace(Vector2 min, float width, string? reference, in UiAsset known, bool missing, string empty = "")
    {
        var height = ImGui.GetFrameHeight();
        var style = ImGui.GetStyle();
        var icon = known.Icon;
        var iconColor = Theme.TextSecondary;
        if (reference == null)
        {
            icon = UiIcon.Link;
            iconColor = Theme.TextMuted;
        }
        else if (missing)
        {
            icon = UiIcon.Warning;
            iconColor = Theme.Error;
        }
        var inset = new Vector2(Points(3f));
        if (icon == known.Icon && known.Thumbnail is { } thumbnail)
            ImGui.GetWindowDrawList().AddImageRounded(thumbnail.Texture, min + inset, min + new Vector2(height) - inset, Vector2.Zero, Vector2.One, Color(Vector4.One), style.FrameRounding);
        else
            DrawIcon(icon, min + new Vector2(height * 0.5f), IconPoints, Color(iconColor));
        // The folders of a file are in the tooltip: with them the name itself would be cut off.
        UiText name = empty;
        if (reference != null)
            name = $"{reference.AsSpan(reference.LastIndexOf('/') + 1)}";
        var room = width - height - Gap(UiSpace.Xs);
        if (reference != null && known.Colors is { Length: > 0 } colors)
        {
            var end = min + new Vector2(width - Gap(UiSpace.Xs), height);
            DrawColors(end - new Vector2(Points(ColorsPoints), height), end, colors);
            room -= Points(ColorsPoints) + Gap(UiSpace.Xs);
        }
        DrawClipped(min + new Vector2(height, style.FramePadding.Y), room, name, Measure(name).X, Color(reference == null ? Theme.TextMuted : Theme.TextPrimary), true);
    }

    private void ChooseAsset(string kind, IAssetSource source, ref string? reference)
    {
        var width = Points(280f);
        Input("##filter", _assetFilter, $"搜索 {kind}", width, ImGui.IsWindowAppearing(), UiIcon.Search);
        if (ImGui.BeginChild("##list"u8, new Vector2(width, Points(200f))))
            AssetRows(source.List(kind), ref reference);
        ImGui.EndChild();
    }

    private void AssetRows(IReadOnlyList<UiAsset> assets, ref string? reference)
    {
        var filter = _assetFilter.Text;
        var found = false;
        for (var i = 0; i < assets.Count; i++)
        {
            var asset = assets[i];
            if (filter.Length > 0 && !asset.Id.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            found = true;
            var min = ImGui.GetCursorScreenPos();
            var width = AvailableWidth;
            ImGui.PushID(i);
            if (ImGui.Selectable("##row"u8, asset.Id == reference, ImGuiSelectableFlags.None, new Vector2(0f, ImGui.GetFrameHeight())))
            {
                reference = asset.Id;
                // Selectable closes only the popup it is directly in; this one sits in a child window.
                ImGui.CloseCurrentPopup();
            }
            ImGui.PopID();
            if (ImGui.IsItemHovered())
                _pointedAsset = asset.Id;
            Tooltip(asset.Id);
            if (i < _choiceAnchors.Length)
                Anchor(_choiceAnchors[i]);
            AssetFace(min, width, asset.Id, asset, false);
        }
        if (!found)
            EmptyState(UiIcon.Search, filter.Length > 0 ? "没有匹配的资产" : "还没有这类资产");
    }
}
