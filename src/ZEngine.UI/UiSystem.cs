using System.Globalization;
using System.Numerics;

namespace ZEngine.UI;

/// <summary>The menu actions as bits.</summary>
[Flags]
public enum UiButtons
{
    None = 0,
    Up = 1,
    Down = 2,
    Left = 4,
    Right = 8,
    Confirm = 16,
    Back = 32,
}

/// <summary>What the player does this frame. The mouse position is in pixels of the target.</summary>
/// <param name="Pressed">Buttons that went down this frame.</param>
/// <param name="Held">Buttons that are down.</param>
public readonly record struct UiFrameInput(UiButtons Pressed, UiButtons Held, Vector2 Mouse, bool MouseMoved, bool MousePressed, bool MouseHeld, float Wheel);

/// <summary>
/// The open screens of a game and how the player uses them. One highlight: the mouse moves it to what it points at, arrows
/// and stick move it to the next control in that direction. Only the topmost screen is shown and reacts. Nothing is
/// computed or allocated while nothing changes (<see cref="Version"/> then stands still).
/// </summary>
public sealed class UiSystem
{
    private const float RepeatDelay = 0.4f;
    private const float RepeatInterval = 0.09f;
    private const UiButtons Directions = UiButtons.Up | UiButtons.Down | UiButtons.Left | UiButtons.Right;

    private readonly List<UiScreen> _stack = [];
    private readonly UiLayout _layout;
    private readonly IUiFonts _fonts;
    private readonly Dictionary<UiControl, (float Value, string Text)> _valueTexts = [];
    private Vector2 _size;
    private float _scale = 1f;
    private int _screensVersion;
    private int _settingsVersion = -1;
    private float _repeat;
    private bool _dirty = true;
    private string _notice = "";
    private float _noticeLeft;

    /// <param name="imageSize">Size of a picture file in pixels; zero while it is not there.</param>
    public UiSystem(UiScreens screens, IUiFonts fonts, Func<string, Vector2>? imageSize = null)
    {
        Screens = screens;
        _fonts = fonts;
        _screensVersion = screens.Version;
        _layout = new UiLayout(fonts, screens.Style, imageSize);
        fonts.Use(screens.Style);
    }

    public UiScreens Screens { get; }

    /// <summary>The screen on top; null while the game has no menu open.</summary>
    public UiScreen? Current => _stack.Count > 0 ? _stack[^1] : null;

    public bool IsOpen => _stack.Count > 0;

    /// <summary>True when the player last used the mouse, so the pointer should show.</summary>
    public bool UsesMouse { get; private set; } = true;

    /// <summary>Set by a button with <see cref="UiAction.Quit"/>; the host ends the game.</summary>
    public bool QuitRequested { get; private set; }

    /// <summary>Reads <see cref="QuitRequested"/> and clears it, for a host that goes on running (the editor).</summary>
    public bool TakeQuitRequest()
    {
        var requested = QuitRequested;
        QuitRequested = false;
        return requested;
    }

    /// <summary>Told when a button is pressed, after its action ran (games hook their own buttons here).</summary>
    public Action<UiScreen, UiControl>? Pressed { get; set; }

    /// <summary>Goes up whenever the picture changes.</summary>
    public int Version { get; private set; }

    /// <summary>The line shown at the bottom of the window; empty when there is none.</summary>
    internal string Notice => _noticeLeft > 0f ? _notice : "";

    internal UiLayout Layout => _layout;

    internal Vector2 Size => _size;

    /// <summary>
    /// Pixels per point: as large as the display asks for, larger in a big window (designs are for 1080 lines), times the
    /// player's choice. In steps of 0.05, so that resizing a window does not make new glyphs with every pixel.
    /// </summary>
    public static float ScaleFor(int height, float displayScale, float playerScale) => MathF.Max(MathF.Round(MathF.Max(displayScale, height / 1080f) * playerScale * 20f) / 20f, 0.5f);

    /// <summary>Opens a screen on top of the others; a file that cannot be used is told through <see cref="Notify"/> and returns false.</summary>
    public bool Open(string name)
    {
        try
        {
            Push(Screens.Open(name));
            return true;
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
        {
            Notify($"无法打开界面 {name}：{e.Message}");
            return false;
        }
    }

    /// <summary>Closes the topmost screen.</summary>
    public void Back()
    {
        if (_stack.Count == 0)
            return;
        _stack.RemoveAt(_stack.Count - 1);
        Forget();
        // The screen below may show settings the closed one changed.
        _settingsVersion = -1;
    }

    /// <summary>Closes every screen.</summary>
    public void CloseAll()
    {
        _stack.Clear();
        Forget();
    }

    /// <summary>Shows a line at the bottom of the window for a few seconds, whether or not a screen is open.</summary>
    public void Notify(string text)
    {
        _notice = text;
        _noticeLeft = Screens.Style.NoticeSeconds;
        _dirty = true;
    }

    /// <summary>One frame: file changes, input, animation, layout.</summary>
    /// <param name="scale">Pixels per point.</param>
    public void Update(in UiFrameInput input, int width, int height, float scale, float seconds)
    {
        Screens.Poll(seconds);
        if (Screens.Version != _screensVersion)
            Rebuild();
        if (_size != new Vector2(width, height) || _scale != scale)
        {
            _size = new Vector2(width, height);
            _scale = scale;
            _dirty = true;
        }
        if (_noticeLeft > 0f)
        {
            _noticeLeft -= seconds;
            _dirty |= _noticeLeft <= 0f;
        }
        if (Current is { } screen)
        {
            if (Screens.Settings.Version != _settingsVersion)
                ReadSettings(screen);
            // The mouse needs rectangles: a screen opened this frame gets them first.
            Arrange(screen);
            React(screen, input, seconds);
        }
        if (Current is { } shown)
        {
            if (Screens.Settings.Version != _settingsVersion)
                ReadSettings(shown);
            Arrange(shown);
            Animate(shown, seconds);
        }
        if (!_dirty)
            return;
        _dirty = false;
        Version++;
    }

    /// <summary>Lays a screen out without a window or input: the rectangles (<see cref="UiScreen.DescribeRects"/>) are then known.</summary>
    public void Show(UiScreen screen, int width, int height, float scale)
    {
        CloseAll();
        Push(screen);
        screen.Shown = 1f;
        Update(default, width, height, scale, 0f);
        Finish(screen.Root);
        Version++;
    }

    /// <summary>The text of a control's value: "80%", "1.2×", a choice's name.</summary>
    internal string ValueText(UiControl control)
    {
        if (_valueTexts.TryGetValue(control, out var known) && known.Value == control.Value)
            return known.Text;
        var text = FormatValue(control);
        _valueTexts[control] = (control.Value, text);
        return text;
    }

    internal int ChoiceCount(UiControl control) => control.Setting.Length > 0 ? Screens.Settings.Definition(control.Setting).Choices.Count : control.Options.Count;

    internal string ChoiceText(UiControl control, int index)
    {
        if (control.Setting.Length > 0)
            return Screens.Settings.Definition(control.Setting).Choices[index].Label;
        return index >= 0 && index < control.Options.Count ? control.Options[index] : "";
    }

    /// <summary>The slider's line between its two ends, for drawing and dragging.</summary>
    internal UiRect SliderTrack(UiControl control)
    {
        var part = _layout.ControlPart(control);
        var knob = _layout.Px(Screens.Style.SliderKnobSize);
        var value = _layout.Px(Screens.Style.ValueWidth);
        var thickness = _layout.Px(Screens.Style.SliderThickness);
        return new UiRect(part.X + knob / 2f, part.Y + MathF.Round((part.Height - thickness) / 2f), MathF.Max(part.Width - value - knob, 1f), thickness);
    }

    internal UiRect DropdownBox(UiControl control)
    {
        var part = _layout.ControlPart(control);
        var height = MathF.Min(_layout.Px(Screens.Style.DropdownHeight), part.Height);
        return part with { Y = part.Y + MathF.Round((part.Height - height) / 2f), Height = height };
    }

    /// <summary>The open list: below its box, above when there is more room, with the first choice it shows when not all fit.</summary>
    internal (UiRect Rect, int First, int Count) ListRect(UiScreen screen)
    {
        var control = screen.OpenList!;
        var box = DropdownBox(control);
        var total = ChoiceCount(control);
        var below = _size.Y - box.Bottom;
        var room = MathF.Max(below, box.Y) - _layout.Px(8f);
        var count = Math.Clamp((int)(room / box.Height), 1, total);
        var up = below < count * box.Height + _layout.Px(8f) && box.Y > below;
        var first = Math.Clamp(screen.ListIndex - count / 2, 0, total - count);
        var height = count * box.Height;
        return (new UiRect(box.X, up ? box.Y - height - _layout.Px(4f) : box.Bottom + _layout.Px(4f), box.Width, height), first, count);
    }

    /// <summary>A slider's range.</summary>
    internal (float Min, float Max) Range(UiControl control)
    {
        if (control.Setting.Length == 0)
            return (control.Min, control.Max);
        var setting = Screens.Settings.Definition(control.Setting);
        return (setting.Min, setting.Max);
    }

    private void Push(UiScreen screen)
    {
        _stack.Add(screen);
        screen.Focused = First(screen);
        screen.Shown = 0f;
        Forget();
        ReadSettings(screen);
        Finish(screen.Root);
    }

    private static UiControl? First(UiScreen screen)
    {
        if (screen.Document.Focus.Length > 0 && screen.Find(screen.Document.Focus) is { } wanted && IsShown(wanted))
            return wanted;
        return screen.Controls.FirstOrDefault(control => control.IsInteractive && IsShown(control));
    }

    private static bool IsShown(UiControl control)
    {
        for (var at = control; at != null; at = at.Parent)
        {
            if (!at.Visible)
                return false;
        }
        return true;
    }

    private void Forget()
    {
        _valueTexts.Clear();
        _repeat = RepeatDelay;
        _dirty = true;
    }

    /// <summary>Files changed: the same screens, built again, with focus and scrolling where they were.</summary>
    private void Rebuild()
    {
        _screensVersion = Screens.Version;
        _layout.Style = Screens.Style;
        _fonts.Use(Screens.Style);
        for (var i = 0; i < _stack.Count; i++)
        {
            var old = _stack[i];
            UiScreen screen;
            try
            {
                screen = Screens.Again(old);
            }
            catch (FormatException)
            {
                continue; // the style lost a token this screen uses; keep what is shown
            }
            screen.Focused = old.Focused != null && screen.Find(old.Focused.Name) is { IsInteractive: true } same && IsShown(same) ? same : First(screen);
            screen.Shown = 1f;
            foreach (var control in screen.Controls)
            {
                if (old.Find(control.Name) is { } before)
                    control.Scroll = before.Scroll;
            }
            ReadSettings(screen);
            Finish(screen.Root);
            _stack[i] = screen;
        }
        Forget();
    }

    private void ReadSettings(UiScreen screen)
    {
        ReadSettings(screen.Root);
        _settingsVersion = Screens.Settings.Version;
        _dirty = true;
    }

    private void ReadSettings(UiControl control)
    {
        if (control.Setting.Length > 0)
            control.Value = Screens.Settings.Get(control.Setting);
        foreach (var child in control.ChildList)
            ReadSettings(child);
    }

    private void Arrange(UiScreen screen)
    {
        if (!_dirty && !HasChanged(screen.Root))
            return;
        _dirty = true;
        _layout.Run(screen.Root, _size.X, _size.Y, _scale);
        if (screen.Focused != null && !IsShown(screen.Focused))
            screen.Focused = First(screen);
    }

    private static bool HasChanged(UiControl control)
    {
        if (control.Changed)
            return true;
        foreach (var child in control.ChildList)
        {
            if (HasChanged(child))
                return true;
        }
        return false;
    }

    // ---- input -------------------------------------------------------------------------------------------

    private void React(UiScreen screen, in UiFrameInput input, float seconds)
    {
        if (input.Pressed != 0)
            UsesMouse = false;
        else if (input.MouseMoved || input.MousePressed)
            UsesMouse = true;
        var pressed = input.Pressed | Repeated(input, seconds);
        if (screen.OpenList != null)
        {
            ReactList(screen, input, pressed);
            return;
        }
        if (screen.Dragged != null)
        {
            Drag(screen, input);
            return;
        }
        ReactMouse(screen, input);
        if (Current != screen)
            return;
        if ((pressed & UiButtons.Back) != 0)
        {
            Back();
            return;
        }
        if (screen.Focused is not { } focused)
            return;
        if ((pressed & UiButtons.Confirm) != 0)
        {
            Activate(screen, focused);
            return;
        }
        var sideways = ((pressed & UiButtons.Right) != 0 ? 1 : 0) - ((pressed & UiButtons.Left) != 0 ? 1 : 0);
        if (sideways != 0 && focused.Type is UiControlType.Slider or UiControlType.Toggle or UiControlType.Dropdown)
            Step(focused, sideways);
        else if (sideways != 0)
            Move(screen, new Vector2(sideways, 0f));
        var down = ((pressed & UiButtons.Down) != 0 ? 1 : 0) - ((pressed & UiButtons.Up) != 0 ? 1 : 0);
        if (down != 0)
            Move(screen, new Vector2(0f, down));
    }

    /// <summary>A held direction counts again after a moment.</summary>
    private UiButtons Repeated(in UiFrameInput input, float seconds)
    {
        var held = input.Held & Directions;
        if (held == 0 || (input.Pressed & Directions) != 0)
        {
            _repeat = RepeatDelay;
            return 0;
        }
        _repeat -= seconds;
        if (_repeat > 0f)
            return 0;
        _repeat = MathF.Max(_repeat + RepeatInterval, 0f);
        return held;
    }

    private void ReactMouse(UiScreen screen, in UiFrameInput input)
    {
        if (input.Wheel != 0f)
            Wheel(screen, input);
        if (!input.MouseMoved && !input.MousePressed)
            return;
        var hit = screen.InteractiveAt(input.Mouse);
        if (hit != null)
            Focus(screen, hit, false);
        if (!input.MousePressed || hit == null)
            return;
        if (hit.Type == UiControlType.Slider)
        {
            screen.Dragged = hit;
            Drag(screen, input);
            return;
        }
        Activate(screen, hit);
    }

    private void Wheel(UiScreen screen, in UiFrameInput input)
    {
        for (var at = screen.ControlAt(input.Mouse); at != null; at = at.Parent)
        {
            if (at.Type != UiControlType.Scroll)
                continue;
            at.Scroll = MathF.Max(at.Scroll - input.Wheel * _layout.Px(Screens.Style.RowHeight), 0f);
            at.Changed = true;
            return;
        }
    }

    private void Drag(UiScreen screen, in UiFrameInput input)
    {
        var slider = screen.Dragged!;
        if (!input.MouseHeld && !input.MousePressed)
        {
            screen.Dragged = null;
            _dirty = true;
            return;
        }
        var track = SliderTrack(slider);
        var (min, max) = Range(slider);
        SetValue(slider, min + Math.Clamp((input.Mouse.X - track.X) / track.Width, 0f, 1f) * (max - min));
    }

    private void ReactList(UiScreen screen, in UiFrameInput input, UiButtons pressed)
    {
        var control = screen.OpenList!;
        var (rect, first, count) = ListRect(screen);
        var total = ChoiceCount(control);
        var index = screen.ListIndex;
        var inside = rect.Contains(input.Mouse);
        if (input.MouseMoved && inside && count == total)
            index = first + (int)((input.Mouse.Y - rect.Y) / (rect.Height / count));
        if ((pressed & UiButtons.Up) != 0)
            index--;
        if ((pressed & UiButtons.Down) != 0)
            index++;
        if (input.Wheel != 0f)
            index -= Math.Sign(input.Wheel);
        index = Math.Clamp(index, 0, total - 1);
        if (index != screen.ListIndex)
        {
            screen.ListIndex = index;
            _dirty = true;
        }
        if (input.MousePressed && inside)
        {
            Choose(first + Math.Clamp((int)((input.Mouse.Y - rect.Y) / (rect.Height / count)), 0, count - 1));
            return;
        }
        if ((pressed & UiButtons.Confirm) != 0)
        {
            Choose(index);
            return;
        }
        if (input.MousePressed || (pressed & UiButtons.Back) != 0)
        {
            screen.OpenList = null;
            _dirty = true;
        }

        void Choose(int choice)
        {
            screen.OpenList = null;
            _dirty = true;
            SetValue(control, choice);
        }
    }

    private void Activate(UiScreen screen, UiControl control)
    {
        switch (control.Type)
        {
            case UiControlType.Toggle:
                SetValue(control, control.Value > 0.5f ? 0f : 1f);
                return;
            case UiControlType.Dropdown:
                screen.OpenList = control;
                screen.ListIndex = (int)control.Value;
                _dirty = true;
                return;
            case UiControlType.Button:
                Run(control);
                Pressed?.Invoke(screen, control);
                return;
        }
    }

    private void Run(UiControl button)
    {
        switch (button.Action)
        {
            case UiAction.Open:
                Open(button.Target);
                return;
            case UiAction.Back:
                Back();
                return;
            case UiAction.Resume:
                CloseAll();
                return;
            case UiAction.Quit:
                QuitRequested = true;
                return;
        }
    }

    private void Step(UiControl control, int direction)
    {
        switch (control.Type)
        {
            case UiControlType.Toggle:
                SetValue(control, direction > 0 ? 1f : 0f);
                return;
            case UiControlType.Dropdown:
                SetValue(control, Math.Clamp(control.Value + direction, 0f, ChoiceCount(control) - 1));
                return;
            default:
                var step = control.Setting.Length > 0 ? Screens.Settings.Definition(control.Setting).Step : control.Step;
                SetValue(control, control.Value + direction * step);
                return;
        }
    }

    private void SetValue(UiControl control, float value)
    {
        if (control.Setting.Length > 0)
        {
            Screens.Settings.Set(control.Setting, value);
            return;
        }
        if (control.Type == UiControlType.Slider)
            value = Math.Clamp(control.Min + MathF.Round((value - control.Min) / control.Step) * control.Step, control.Min, control.Max);
        control.Value = value;
    }

    // ---- focus -------------------------------------------------------------------------------------------

    private void Focus(UiScreen screen, UiControl control, bool reveal)
    {
        if (screen.Focused != control)
        {
            screen.Focused = control;
            _dirty = true;
        }
        if (reveal)
            Reveal(control);
    }

    /// <summary>Goes to the nearest control in a direction; up and down wrap around at the ends.</summary>
    private void Move(UiScreen screen, Vector2 direction)
    {
        var origin = screen.Focused!.Rect;
        var next = Nearest(screen.Root, screen.Focused, origin, direction, null, float.MaxValue).Best;
        if (next == null && direction.Y != 0f)
        {
            next = Nearest(screen.Root, screen.Focused, origin with { Y = origin.Y - direction.Y * 1e6f }, direction, null, float.MaxValue).Best;
        }
        if (next != null)
            Focus(screen, next, true);
    }

    private static (UiControl? Best, float Score) Nearest(UiControl control, UiControl skip, in UiRect origin, Vector2 direction, UiControl? best, float bestScore)
    {
        if (!control.Visible)
            return (best, bestScore);
        if (control.IsInteractive && control != skip)
        {
            var to = control.Rect;
            var along = Vector2.Dot(to.Center - origin.Center, direction);
            // Distance between the spans across the direction: controls in line with this one come first.
            var gap = direction.X != 0f ? MathF.Max(to.Y - origin.Bottom, origin.Y - to.Bottom) : MathF.Max(to.X - origin.Right, origin.X - to.Right);
            var isBeside = direction.X == 0f || gap < 0f;
            var score = along + 4f * MathF.Max(gap, 0f) + 0.1f * MathF.Abs(direction.X != 0f ? to.Center.Y - origin.Center.Y : to.Center.X - origin.Center.X);
            if (along > 0.5f && isBeside && score < bestScore)
                (best, bestScore) = (control, score);
        }
        foreach (var child in control.ChildList)
            (best, bestScore) = Nearest(child, skip, origin, direction, best, bestScore);
        return (best, bestScore);
    }

    /// <summary>Scrolls until the control can be seen, with a little of what comes next.</summary>
    private void Reveal(UiControl control)
    {
        for (var at = control.Parent; at != null; at = at.Parent)
        {
            if (at.Type != UiControlType.Scroll)
                continue;
            var view = at.Rect.Inset(_layout.Px(at.Padding));
            var room = MathF.Min(_layout.Px(Screens.Style.RowHeight) / 2f, MathF.Max((view.Height - control.Rect.Height) / 2f, 0f));
            var above = view.Y + room - control.Rect.Y;
            var below = control.Rect.Bottom + room - view.Bottom;
            if (above > 0f)
                at.Scroll = MathF.Max(at.Scroll - above, 0f);
            else if (below > 0f)
                at.Scroll += below;
            at.Changed |= above > 0f || below > 0f;
        }
    }

    // ---- animation ---------------------------------------------------------------------------------------

    private void Animate(UiScreen screen, float seconds)
    {
        var step = Screens.Style.FocusSeconds > 0f ? seconds / Screens.Style.FocusSeconds : 1f;
        if (screen.Shown < 1f)
        {
            screen.Shown = MathF.Min(screen.Shown + step, 1f);
            _dirty = true;
        }
        Animate(screen, screen.Root, step);
    }

    private void Animate(UiScreen screen, UiControl control, float step)
    {
        if (control.IsInteractive)
        {
            control.FocusAmount = Approach(control.FocusAmount, control == screen.Focused ? 1f : 0f, step);
            if (control.Type == UiControlType.Toggle)
                control.KnobAmount = Approach(control.KnobAmount, control.Value, step);
        }
        foreach (var child in control.ChildList)
            Animate(screen, child, step);
    }

    private float Approach(float value, float goal, float step)
    {
        if (value == goal)
            return value;
        _dirty = true;
        return value < goal ? MathF.Min(value + step, goal) : MathF.Max(value - step, goal);
    }

    // A new screen starts with its knobs in place and its first control highlighted.
    private void Finish(UiControl control)
    {
        control.FocusAmount = Current != null && control == Current.Focused ? 1f : 0f;
        control.KnobAmount = control.Type == UiControlType.Toggle ? control.Value : 0f;
        foreach (var child in control.ChildList)
            Finish(child);
    }

    private string FormatValue(UiControl control)
    {
        if (control.Type == UiControlType.Dropdown)
            return ChoiceText(control, (int)control.Value);
        var suffix = control.Setting.Length > 0 ? Screens.Settings.Definition(control.Setting).Suffix : "";
        if (suffix == "%")
            return string.Create(CultureInfo.InvariantCulture, $"{MathF.Round(control.Value * 100f)}%");
        return string.Create(CultureInfo.InvariantCulture, $"{control.Value:0.##}{suffix}");
    }
}
