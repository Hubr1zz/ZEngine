using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using Hexa.NET.ImGui;

namespace ZEngine.Tools.Kit;

/// <summary>
/// Property rows: mark, name and value widget in three columns that line up over all rows of a panel. Every field has the
/// hover tooltip, the right click menu and the disabled and error states of <see cref="UiField"/>, and reports what the
/// human did as <see cref="UiEdit"/>.
/// </summary>
public sealed unsafe partial class Ui
{
    private const int TextBytes = 1024;
    private const float MarkPoints = 14f;

    private readonly byte[] _shownText = new byte[TextBytes];
    private readonly byte[] _typedText = new byte[TextBytes];
    private uint _typedId;
    private bool _inProperties;
    private bool _implicitProperties;
    private bool _markColumn;
    private bool _labelHovered;

    /// <summary>The rows inside line up in columns, also with other property rows of the same panel; the human can drag the border between names and values.</summary>
    /// <param name="marks">Keeps a column for <see cref="UiField.Mark"/>; switch it off when no row has one.</param>
    public UiScope Properties(bool marks = true) => new(this, UiScope.Kind.Properties, BeginProperties(marks));

    private bool BeginProperties(bool marks)
    {
        if (!ImGui.BeginTable(marks ? "##properties"u8 : "##plain"u8, marks ? 3 : 2, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Resizable | ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.NoSavedSettings))
            return false;
        if (marks)
            ImGui.TableSetupColumn("mark"u8, ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, Points(MarkPoints));
        ImGui.TableSetupColumn("name"u8, ImGuiTableColumnFlags.WidthStretch, 0.4f);
        ImGui.TableSetupColumn("value"u8, ImGuiTableColumnFlags.WidthStretch, 0.6f);
        _inProperties = true;
        _markColumn = marks;
        return true;
    }

    internal void EndProperties(bool visible)
    {
        _inProperties = false;
        if (visible)
            ImGui.EndTable();
    }

    // ---- numbers ---------------------------------------------------------------------------------------------

    /// <summary>
    /// A number. Without limits: drag sideways to change it, double click to type. With a limited <paramref name="range"/>:
    /// a bar whose end follows the mouse, Ctrl+click to type.
    /// </summary>
    public UiEdit Number(in UiField field, ref float value, float? defaultValue = null, UiRange? range = null)
    {
        if (!BeginField(field, out var edit))
            return edit;
        edit.Changed = DragFloat(ref value, range ?? UiRange.Free(), ImGui.CalcItemWidth(), default);
        UiText text = $"{value}";
        if (EndField(field, text, defaultValue is { } standard && standard != value, ref edit))
            value = defaultValue!.Value;
        return edit;
    }

    /// <summary>A whole number; limited and with a fill bar when <paramref name="max"/> is above <paramref name="min"/>.</summary>
    public UiEdit Number(in UiField field, ref int value, int? defaultValue = null, int min = 0, int max = 0)
    {
        if (!BeginField(field, out var edit))
            return edit;
        var number = value;
        var limited = max > min;
        BeginBar(ImGui.CalcItemWidth(), limited ? (number - min) / (float)(max - min) : 0f);
        if (limited)
            edit.Changed = ImGui.SliderScalar("##value"u8, ImGuiDataType.S32, &number, &min, &max, (byte*)null, ImGuiSliderFlags.AlwaysClamp);
        else
            edit.Changed = ImGui.DragScalar("##value"u8, ImGuiDataType.S32, &number, 0.2f, null, null, (byte*)null, ImGuiSliderFlags.None);
        EndBar(!limited);
        value = number;
        UiText text = $"{value}";
        if (EndField(field, text, defaultValue is { } standard && standard != value, ref edit))
            value = defaultValue!.Value;
        return edit;
    }

    /// <summary>Two numbers with the axis colors (x, y) at their left edges.</summary>
    public UiEdit Vector(in UiField field, ref Vector2 value, Vector2? defaultValue = null, UiRange? range = null)
    {
        if (!BeginField(field, out var edit))
            return edit;
        edit.Changed = Components(MemoryMarshal.CreateSpan(ref value.X, 2), range ?? UiRange.Free(), ImGui.CalcItemWidth(), false);
        UiText text = $"{value.X} {value.Y}";
        if (EndField(field, text, defaultValue is { } standard && standard != value, ref edit))
            value = defaultValue!.Value;
        return edit;
    }

    /// <summary>Three numbers with the axis colors (x, y, z) at their left edges.</summary>
    public UiEdit Vector(in UiField field, ref Vector3 value, Vector3? defaultValue = null, UiRange? range = null)
    {
        if (!BeginField(field, out var edit))
            return edit;
        edit.Changed = Components(MemoryMarshal.CreateSpan(ref value.X, 3), range ?? UiRange.Free(), ImGui.CalcItemWidth(), false);
        UiText text = $"{value.X} {value.Y} {value.Z}";
        if (EndField(field, text, defaultValue is { } standard && standard != value, ref edit))
            value = defaultValue!.Value;
        return edit;
    }

    /// <summary>A color as three numbers (may exceed 1) and a swatch that opens a picker.</summary>
    public UiEdit Color(in UiField field, ref Vector3 value, Vector3? defaultValue = null, int decimals = 2)
    {
        if (!BeginField(field, out var edit))
            return edit;
        var size = ImGui.GetFrameHeight();
        var width = ImGui.CalcItemWidth();
        var picked = Swatch(ref value, size);
        ImGui.SameLine(0f, Gap(UiSpace.Xs));
        var dragged = Components(MemoryMarshal.CreateSpan(ref value.X, 3), new UiRange(0f, 0f, "", decimals, 0.005f), width - size - Gap(UiSpace.Xs), true);
        edit.Changed = picked || dragged;
        UiText text = $"{value.X} {value.Y} {value.Z}";
        if (EndField(field, text, defaultValue is { } standard && standard != value, ref edit))
            value = defaultValue!.Value;
        return edit;
    }

    private bool Swatch(ref Vector3 value, float size)
    {
        if (ImGui.InvisibleButton("##swatch"u8, new Vector2(size)))
            ImGui.OpenPopup("##picker"u8);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var list = ImGui.GetWindowDrawList();
        var radius = ImGui.GetStyle().FrameRounding;
        list.AddRectFilled(min, max, Color(new Vector4(Vector3.Clamp(value, Vector3.Zero, Vector3.One), 1f)), radius);
        list.AddRect(min, max, Color(Theme.Border), radius, ImDrawFlags.None, ThemeStyle.Line(Theme.BorderWidth, Scale));
        FieldFrame(min, max, ImGui.IsItemHovered(), ImGui.IsItemActive());
        Tooltip("打开取色器");
        if (!BeginPopup("##picker"))
            return false;
        ImGui.SetNextItemWidth(Points(220f));
        var color = value;
        var changed = ImGui.ColorPicker3("##color"u8, &color.X, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.Hdr | ImGuiColorEditFlags.NoSidePreview | ImGuiColorEditFlags.NoOptions | ImGuiColorEditFlags.DisplayRgb);
        ImGui.EndPopup();
        value = color;
        return changed;
    }

    /// <summary>Two or three drag numbers sharing <paramref name="width"/>, with their axis (or red, green, blue) color at the left edge.</summary>
    private bool Components(Span<float> values, in UiRange range, float width, bool color)
    {
        var gap = Gap(UiSpace.Xs);
        var each = MathF.Floor((width - gap * (values.Length - 1)) / values.Length);
        var changed = false;
        for (var i = 0; i < values.Length; i++)
        {
            if (i > 0)
                ImGui.SameLine(0f, gap);
            ImGui.PushID(i);
            changed |= DragFloat(ref values[i], range, i == values.Length - 1 ? width - (each + gap) * i : each, AxisColor(i));
            Tooltip(PartName(i, color));
            ImGui.PopID();
        }
        return changed;
    }

    private Vector4 AxisColor(int index) => index switch
    {
        0 => Theme.AxisX,
        1 => Theme.AxisY,
        _ => Theme.AxisZ,
    };

    private static string PartName(int index, bool color) => index switch
    {
        0 => color ? "红" : "X",
        1 => color ? "绿" : "Y",
        _ => color ? "蓝" : "Z",
    };

    private bool DragFloat(ref float value, in UiRange range, float width, Vector4 stripe)
    {
        var min = ImGui.GetCursorScreenPos();
        var low = range.Min;
        var high = range.Max;
        BeginBar(width, range.Limited ? (value - low) / (high - low) : 0f);
        UiText format = $"%.{range.Decimals}f";
        // The text is a printf format: a percent sign in the unit must not start another placeholder.
        foreach (var letter in range.Unit == "deg" ? "°" : range.Unit ?? "")
        {
            format.AppendFormatted(letter);
            if (letter == '%')
                format.AppendFormatted(letter);
        }
        ImGui.SetNextItemWidth(width);
        var number = value;
        bool changed;
        if (range.Limited)
            changed = ImGui.SliderScalar("##value"u8, ImGuiDataType.Float, &number, &low, &high, format.Pointer, ImGuiSliderFlags.AlwaysClamp);
        else
            changed = ImGui.DragScalar("##value"u8, ImGuiDataType.Float, &number, range.DragSpeed, null, null, format.Pointer, ImGuiSliderFlags.None);
        EndBar(!range.Limited);
        if (stripe.W > 0f)
            ImGui.GetWindowDrawList().AddRectFilled(min, min + new Vector2(Points(StripePoints), ImGui.GetFrameHeight()), Color(stripe), ImGui.GetStyle().FrameRounding, ImDrawFlags.RoundCornersLeft);
        if (changed)
            value = number;
        return changed;
    }

    /// <summary>Draws the field background with a fill of <paramref name="amount"/> below the number widget that follows.</summary>
    private void BeginBar(float width, float amount)
    {
        var min = ImGui.GetCursorScreenPos();
        var max = min + new Vector2(width, ImGui.GetFrameHeight());
        var radius = ImGui.GetStyle().FrameRounding;
        var list = ImGui.GetWindowDrawList();
        list.AddRectFilled(min, max, ImGui.GetColorU32(ImGuiCol.FrameBg), radius);
        var filled = MathF.Round(width * Math.Clamp(amount, 0f, 1f));
        if (filled >= 1f)
        {
            list.AddRectFilled(min, max with { X = min.X + filled }, Color(Theme.Accent with { W = 0.3f }), radius, filled >= width ? ImDrawFlags.RoundCornersAll : ImDrawFlags.RoundCornersLeft);
            list.AddRectFilled(new Vector2(min.X + MathF.Max(filled - Points(2f), 0f), min.Y), max with { X = min.X + filled }, Color(Theme.Accent));
        }
        ImGui.PushStyleColor(ImGuiCol.FrameBg, 0u);
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, Theme.TextPrimary with { W = 0.04f });
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, 0u);
        // The fill replaces ImGui's slider grab.
        ImGui.PushStyleColor(ImGuiCol.SliderGrab, 0u);
        ImGui.PushStyleColor(ImGuiCol.SliderGrabActive, 0u);
        ImGui.PushStyleVar(ImGuiStyleVar.GrabMinSize, 1f);
    }

    private void EndBar(bool drag)
    {
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(5);
        var active = ImGui.IsItemActive();
        FieldFrame(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), ImGui.IsItemHovered(), active);
        if (drag && (active || ImGui.IsItemHovered()))
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);
    }

    // ---- choices and text ------------------------------------------------------------------------------------

    /// <summary>On or off.</summary>
    public UiEdit Toggle(in UiField field, ref bool value, bool? defaultValue = null)
    {
        if (!BeginField(field, out var edit))
            return edit;
        edit.Changed = ImGui.Checkbox("##value"u8, ref value);
        FieldFrame(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), ImGui.IsItemHovered(), ImGui.IsItemActive());
        if (EndField(field, value ? "1" : "0", defaultValue is { } standard && standard != value, ref edit))
            value = defaultValue!.Value;
        return edit;
    }

    // Entries of the list that is open, for UI scripts.
    private static readonly string[] _choiceAnchors = [.. Enumerable.Range(0, 32).Select(i => $"choice.{i}")];

    /// <summary>One of several named options, in a drop-down list.</summary>
    public UiEdit Choice(in UiField field, ref int index, ReadOnlySpan<string> options, int? defaultIndex = null)
    {
        if (!BeginField(field, out var edit))
            return edit;
        UiText current = index >= 0 && index < options.Length ? options[index] : "（无效）";
        var opened = ImGui.BeginCombo("##value"u8, current.Pointer, ImGuiComboFlags.HeightLarge | ImGuiComboFlags.NoArrowButton);
        if (opened)
        {
            CloseOnEscape();
            for (var i = 0; i < options.Length; i++)
            {
                UiText option = options[i];
                if (ImGui.Selectable(option.Pointer, i == index) && i != index)
                {
                    index = i;
                    edit.Changed = true;
                }
                if (i < _choiceAnchors.Length)
                    Anchor(_choiceAnchors[i]);
                if (i == index)
                    ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }
        var max = ImGui.GetItemRectMax();
        DrawIcon(UiIcon.Collapse, max - new Vector2(ImGui.GetFrameHeight() * 0.5f), 10f, Color(Theme.TextSecondary));
        FieldFrame(ImGui.GetItemRectMin(), max, ImGui.IsItemHovered(), opened);
        if (EndField(field, current, defaultIndex is { } standard && standard != index, ref edit))
            index = defaultIndex!.Value;
        return edit;
    }

    /// <summary>One value of an enum. <paramref name="names"/> are the shown names in the order of the enum's values; default: the C# names.</summary>
    public UiEdit Choice<T>(in UiField field, ref T value, T? defaultValue = null, ReadOnlySpan<string> names = default)
        where T : struct, Enum
    {
        var index = EnumValues<T>.IndexOf(value);
        int? standard = null;
        if (defaultValue is { } wanted)
            standard = EnumValues<T>.IndexOf(wanted);
        var edit = Choice(field, ref index, names.IsEmpty ? EnumValues<T>.Names : names, standard);
        if (edit.Changed && index >= 0)
            value = EnumValues<T>.Values[index];
        return edit;
    }

    private static class EnumValues<T>
        where T : struct, Enum
    {
        public static readonly T[] Values = Enum.GetValues<T>();
        public static readonly string[] Names = Enum.GetNames<T>();

        /// <summary>Not <see cref="Array.IndexOf{T}(T[], T)"/>, which boxes enum values.</summary>
        public static int IndexOf(T value)
        {
            for (var i = 0; i < Values.Length; i++)
            {
                if (EqualityComparer<T>.Default.Equals(Values[i], value))
                    return i;
            }
            return -1;
        }
    }

    /// <summary>One line of text, applied on Enter or when leaving the field; Esc keeps the old text.</summary>
    public UiEdit TextLine(in UiField field, ref string value, string? defaultValue = null, UiText hint = default)
    {
        if (!BeginField(field, out var edit))
            return edit;
        var id = ImGui.GetID("##value"u8);
        var typing = _typedId == id;
        var buffer = typing ? _typedText : _shownText;
        if (!typing)
            Fill(buffer, value);
        fixed (byte* bytes = buffer)
            ImGui.InputTextWithHint("##value"u8, hint.Pointer, bytes, TextBytes, ImGuiInputTextFlags.None);
        var active = ImGui.IsItemActive();
        if (active && !typing)
            buffer.CopyTo(_typedText, 0);
        if (active)
            _typedId = id;
        else if (typing)
            _typedId = 0;
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            var text = Decode(buffer);
            edit.Changed = text != value;
            value = text;
        }
        FieldFrame(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), ImGui.IsItemHovered(), active);
        if (EndField(field, value, defaultValue != null && defaultValue != value, ref edit))
            value = defaultValue!;
        return edit;
    }

    /// <summary>A text box outside property rows (search, a note), updated on every key. Returns true when the text changed.</summary>
    /// <param name="width">Pixels; 0 = the rest of the row.</param>
    /// <param name="focus">Puts the caret into it this frame.</param>
    public bool Input(UiText id, UiInput input, UiText hint, float width = 0f, bool focus = false, UiIcon icon = UiIcon.None)
    {
        var padding = ImGui.GetStyle().FramePadding;
        var indent = icon == UiIcon.None ? 0f : Points(IconPoints) + Gap(UiSpace.Xs);
        ImGui.SetNextItemWidth(width > 0f ? width : -1f);
        if (focus)
            ImGui.SetKeyboardFocusHere();
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, padding with { X = padding.X + indent });
        bool changed;
        fixed (byte* bytes = input.Buffer)
            changed = ImGui.InputTextWithHint(id.Pointer, hint.Pointer, bytes, (nuint)input.Buffer.Length, ImGuiInputTextFlags.None);
        ImGui.PopStyleVar();
        var min = ImGui.GetItemRectMin();
        if (icon != UiIcon.None)
            DrawIcon(icon, min + new Vector2(padding.X + Points(IconPoints) * 0.5f, ImGui.GetFrameHeight() * 0.5f), IconPoints, Color(Theme.TextMuted));
        FieldFrame(min, ImGui.GetItemRectMax(), ImGui.IsItemHovered(), ImGui.IsItemActive());
        if (changed)
            input.Refresh();
        return changed;
    }

    /// <summary>The text as UTF-8 with a 0 at the end; cut at a whole character when it is too long.</summary>
    internal static void Fill(byte[] buffer, string text)
    {
        Utf8.FromUtf16(text, buffer.AsSpan(0, buffer.Length - 1), out _, out var length);
        buffer[length] = 0;
    }

    internal static string Decode(byte[] buffer)
    {
        var end = Array.IndexOf(buffer, (byte)0);
        return Encoding.UTF8.GetString(buffer, 0, end < 0 ? buffer.Length : end);
    }

    // ---- the row around every field --------------------------------------------------------------------------

    /// <summary>A value that cannot be edited, e.g. a computed number.</summary>
    public UiEdit Readout(in UiField field, UiText value)
    {
        if (!BeginField(field, out var edit))
            return edit;
        AlignToFields();
        Clipped(value, UiTone.Secondary);
        EndField(field, value, false, ref edit);
        return edit;
    }

    /// <summary>Starts a row: mark, name, then the cursor is in the value column with the width set. False when no row can be drawn.</summary>
    private bool BeginField(in UiField field, out UiEdit edit)
    {
        edit = default;
        if (_bareFields)
        {
            UiText bare = field.Id ?? field.Label;
            ImGui.PushID(bare.Pointer);
            _labelHovered = false;
            BeginValue(field);
            return true;
        }
        if (!_inProperties)
        {
            _implicitProperties = BeginProperties(field.Mark != UiMark.None);
            if (!_implicitProperties)
                return false;
        }
        UiText id = field.Id ?? field.Label;
        ImGui.PushID(id.Pointer);
        ImGui.TableNextRow();
        if (_markColumn)
        {
            ImGui.TableNextColumn();
            edit.MarkToggled = field.Mark != UiMark.None && MarkButton(field.Mark, field.DisabledReason == null);
        }
        ImGui.TableNextColumn();
        FieldName(field);
        ImGui.TableNextColumn();
        BeginValue(field);
        return true;
    }

    private void BeginValue(in UiField field)
    {
        var width = MathF.Max(AvailableWidth, 1f);
        // Grouped, so that the row has one rectangle to hover and to click, whatever the widget consists of.
        ImGui.BeginGroup();
        ImGui.BeginDisabled(field.DisabledReason != null);
        ImGui.SetNextItemWidth(width);
    }

    private void FieldName(in UiField field)
    {
        UiText label = field.Edited ? $"{field.Label} *" : field.Label;
        var min = ImGui.GetCursorScreenPos();
        var size = new Vector2(MathF.Max(AvailableWidth, 1f), ImGui.GetFrameHeight());
        ImGui.InvisibleButton("##name"u8, size, ImGuiButtonFlags.MouseButtonRight);
        _labelHovered = ImGui.IsItemHovered();
        var color = Theme.TextSecondary;
        if (field.Error != null)
            color = Theme.Error;
        else if (field.Edited)
            color = Theme.Warning;
        if (field.DisabledReason != null)
            color.W = Theme.DisabledOpacity;
        if (field.Overridden)
        {
            var edge = new Vector2(ImGui.GetWindowPos().X + Points(1f), min.Y);
            ImGui.GetWindowDrawList().PushClipRectFullScreen();
            ImGui.GetWindowDrawList().AddRectFilled(edge, edge + new Vector2(Points(StripePoints), size.Y), Color(Theme.Accent));
            ImGui.GetWindowDrawList().PopClipRect();
            if (field.Error == null && !field.Edited)
                color = Theme.TextPrimary with { W = color.W };
            ImGui.PushFont(_fonts.Strong, 0f);
        }
        var cut = DrawClipped(min + new Vector2(0f, ImGui.GetStyle().FramePadding.Y), size.X, label, Measure(label).X, Color(color), false);
        if (field.Overridden)
            ImGui.PopFont();
        if (field.DisabledReason != null)
            Tooltip($"{field.Label}\n不可用：{field.DisabledReason}");
        else if (cut && field.Tooltip != null)
            Tooltip($"{field.Label}\n{field.Tooltip}");
        else
            Tooltip(cut ? field.Label : field.Tooltip);
    }

    /// <summary>Ends a row: outline and text of the error state, context menu. Returns true when the caller must set the default value.</summary>
    private bool EndField(in UiField field, UiText value, bool canReset, ref UiEdit edit)
    {
        ImGui.EndDisabled();
        ImGui.EndGroup();
        var valueHovered = Hovered;
        if (field.DisabledReason != null)
            Tooltip($"不可用：{field.DisabledReason}");
        if (field.Error != null)
        {
            ImGui.GetWindowDrawList().AddRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), Color(Theme.Error), ImGui.GetStyle().FrameRounding, ImDrawFlags.None, ThemeStyle.Line(Theme.FocusWidth, Scale));
            Wrapped(field.Error, UiTone.Error);
        }
        if ((valueHovered || _labelHovered) && ImGui.IsMouseReleased(ImGuiMouseButton.Right))
            ImGui.OpenPopup("##menu"u8);
        if (BeginMenuPopup("##menu"))
        {
            FieldMenu(field, value, canReset, ref edit);
            ImGui.EndPopup();
        }
        ImGui.PopID();
        if (_implicitProperties)
        {
            _implicitProperties = false;
            EndProperties(true);
        }
        return edit.Reset;
    }

    private void FieldMenu(in UiField field, UiText value, bool canReset, ref UiEdit edit)
    {
        var editable = field.DisabledReason == null;
        if (MenuItem("复制值"))
            ImGui.SetClipboardText(value.Pointer);
        if (MenuItem(field.ResetLabel ?? "恢复默认", false, canReset && editable))
            edit.Reset = edit.Changed = true;
        if (field.Overridden)
        {
            if (MenuItem("恢复为预制体的值", false, editable))
                edit.Reverted = true;
            if (MenuItem("应用到预制体", false, editable))
                edit.Applied = true;
        }
        if (field.Mark != UiMark.None && MenuItem(field.Mark == UiMark.Tuned ? "取消人调标记" : "标为人调过", false, editable))
            edit.MarkToggled = true;
    }

    /// <summary>The mark left of a name; returns true when clicked.</summary>
    private bool MarkButton(UiMark mark, bool enabled)
    {
        ImGui.BeginDisabled(!enabled);
        var clicked = ImGui.InvisibleButton("##mark"u8, new Vector2(Points(MarkPoints), ImGui.GetFrameHeight()));
        ImGui.EndDisabled();
        var center = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f;
        var hovered = ImGui.IsItemHovered();
        var opacity = enabled ? 1f : Theme.DisabledOpacity;
        if (hovered)
            ImGui.GetWindowDrawList().AddCircleFilled(center, Points(6.5f), Color(Theme.TextPrimary with { W = 0.1f }));
        switch (mark)
        {
            case UiMark.Tuned:
                DrawDot(center, Points(4f), Color(Theme.Tuned with { W = opacity }), false);
                Tooltip("人调过或确认过的值（@tuned）\n点击取消标记，保存后写入文件");
                break;
            case UiMark.AiChanged:
                DrawDiamond(center, Points(5f), Color(Theme.AiChanged with { W = opacity }));
                Tooltip("人调过的值后来被 AI 改了，请看一眼\n点击确认，保存后写入文件");
                break;
            default:
                ImGui.GetWindowDrawList().AddCircle(center, Points(3.5f), Color(Theme.TextMuted with { W = opacity * (hovered ? 1f : 0.6f) }), 0, ThemeStyle.Line(Theme.BorderWidth, Scale));
                Tooltip("没有标记\n点击标为人调过（@tuned），保存后写入文件");
                break;
        }
        return clicked;
    }

    private static void DrawDiamond(Vector2 center, float radius, uint color)
    {
        var across = new Vector2(radius, 0f);
        var down = new Vector2(0f, radius);
        ImGui.GetWindowDrawList().AddQuadFilled(center - down, center + across, center + down, center - across, color);
    }

    /// <summary>Outline of a value widget: accent while used, brighter under the mouse.</summary>
    private void FieldFrame(Vector2 min, Vector2 max, bool hovered, bool active)
    {
        hovered |= _preview == UiPreview.Hovered;
        active |= _preview == UiPreview.Pressed;
        if (!hovered && !active)
            return;
        var color = active ? Theme.Accent : ThemeStyle.Mix(Theme.Border, Theme.TextPrimary, 0.35f);
        ImGui.GetWindowDrawList().AddRect(min, max, Color(color), ImGui.GetStyle().FrameRounding, ImDrawFlags.None, ThemeStyle.Line(active ? Theme.FocusWidth : Theme.BorderWidth, Scale));
    }
}

/// <summary>Text being typed into <see cref="Ui.Input"/>; owned by the panel.</summary>
public sealed class UiInput
{
    /// <param name="bytes">Longest text in UTF-8 bytes (a Chinese character takes three).</param>
    public UiInput(int bytes = 256)
    {
        Buffer = new byte[bytes + 1];
    }

    internal byte[] Buffer { get; }

    public string Text { get; private set; } = "";

    /// <summary>Replaces the text (cut when too long).</summary>
    public void Set(string text)
    {
        Ui.Fill(Buffer, text);
        Refresh();
    }

    internal void Refresh() => Text = Ui.Decode(Buffer);
}
