using System.Globalization;
using System.Numerics;
using ZEngine.Platform;
using ZEngine.Runtime;
using ZEngine.Tools;

namespace ZTestbed;

/// <summary>
/// UI automation for window runs (verification only, see <c>tools/verify-feedback-panel.ps1</c>). The environment
/// variable <see cref="EnvironmentVariable"/> names a text file with one step per line, <c>wait command argument</c>
/// (<c>#</c> starts a comment). Steps run in file order; the wait is counted from the step before, in frames
/// (<c>10</c>) or seconds (<c>1.5s</c>; a frame counts for at most <see cref="MaxFrameSeconds"/>, so a stall such as
/// saving an entry does not use up the wait). Input goes through the SDL event queue, the same path as real keys,
/// committed text and the mouse; gamepad input comes from a virtual device SDL treats like a real one. The real
/// keyboard, mouse and gamepads are ignored meanwhile (<see cref="Window.OnlyPushedInput"/>). The window stays
/// hidden unless the run has --show (<see cref="RunWindow"/>).
/// <para>
/// How to wait: for something to appear or go away, the <c>wait</c> command; for time (fades, a held key repeating, files
/// being polled), seconds; for the program to take a step (layout after an edit, press to release), frames, of which a hidden
/// run draws up to 265 per second. A part is on screen before its fade is over.
/// </para>
/// </summary>
/// <example>
/// <code>
/// 2s   click toolbar.feedback   # or "click 120,40": a named UI part (ToolsHost.TryGetAnchor) or window coordinates
/// 0.5s shot  panel.png          # this frame with the tool UI on it, into the --out folder
/// 5    text  跳起来穿墙了
/// 5    move  feedback.dirty
/// 1s   key   Return             # SDL key name: F9, Return, Escape, F1 ...
/// 1s   key   Ctrl+Z             # with Ctrl, Shift or Alt
/// 1s   hold  Ctrl               # held from now on, for clicks and drags; "none" lets go
/// 5    click viewport@40,-25    # a UI part plus an offset in pixels
/// 1s   pad   left_stick 0,1     # virtual gamepad, plugged in on first use: control (input map name without pad.), x[,y]; stays until set again
/// 1s   pad   unplug             # takes it out again
/// 5    press tuning.key.fog.density  # left button down; then "move" drags, "release" (same argument) lets go
/// 5    release 900,200
/// 5    rclick tuning.key.fog.density # right click: the field's menu
/// 5    wheel -5                  # wheel clicks at the last mouse position; negative scrolls down
/// 5    scale 1.5                 # UI scale in place of the display's
/// 5    alloc 60                  # prints what the tool UI and the game's menu allocated over the next 60 frames
/// 5    click menu.settings       # a control of the game's open screen (GameMenu), by its name in the .ui file
/// 5    expect pause              # fails unless this screen of the game is on top; "none" = no menu
/// 0    wait menu.back 5s        # goes on once this part is on screen; fails after 5 s of real time (the default)
/// 0    wait !menu.back          # the same for a part that goes away
/// 1s   quit  now                # ends the run
/// </code>
/// </example>
internal sealed class UiScript
{
    public const string EnvironmentVariable = "ZTESTBED_UI_SCRIPT";

    /// <summary>Frames a key or mouse button stays down.</summary>
    private const int HoldFrames = 2;

    /// <summary>Frames between moving to a target and clicking it: overlapping widgets such as tabs take a click only once they were hovered.</summary>
    private const int HoverFrames = 2;

    /// <summary>Longest time one frame adds to the script clock.</summary>
    private const double MaxFrameSeconds = 0.05;

    /// <summary>Time limit of a <c>wait</c> without one.</summary>
    private const double DefaultWaitLimit = 5;

    private readonly List<Step> _steps;
    private readonly List<(int Frame, Action Input)> _later = [];
    private GameMenu? _menu;
    private VirtualGamepad? _pad;
    private string? _held;
    private int _next;
    private int _lastFrame;
    private double _lastSeconds;
    private double _clock;
    private double _previousSeconds;
    private double _waitStart = -1;
    private Vector2 _mouse;
    private bool _mouseUsed;
    private int _allocationFrames;
    private int _allocationLeft;
    private long _allocationSum;
    private long _allocationMost;
    private long _menuAllocationSum;
    private long _menuAllocationMost;

    /// <param name="WaitFrames">Frames to wait after the previous step, or -1 when the wait is <paramref name="WaitSeconds"/>.</param>
    private readonly record struct Step(int WaitFrames, double WaitSeconds, string Command, string Argument, int Line);

    private UiScript(List<Step> steps)
    {
        _steps = steps;
    }

    /// <summary>Steps that could not run (unknown key, anchor not on screen); the run then fails.</summary>
    public int Failures { get; private set; }

    /// <summary>True once the script's <c>quit</c> step ran.</summary>
    public bool Quit { get; private set; }

    /// <summary>Loads the script named by the environment variable; null when it is not set. Throws <see cref="FormatException"/> on a malformed line.</summary>
    public static UiScript? FromEnvironment()
    {
        var path = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (string.IsNullOrEmpty(path))
            return null;
        var script = Parse(File.ReadAllText(path));
        Console.WriteLine($"ui-script: {path} ({script._steps.Count} steps)");
        return script;
    }

    public static UiScript Parse(string text)
    {
        var steps = new List<Step>();
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var comment = line.IndexOf('#');
            if (comment >= 0)
                line = line[..comment];
            var parts = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;
            if (parts.Length < 3 || !TryParseWait(parts[0], out var frames, out var seconds))
                throw new FormatException($"ui-script: line {i + 1}: expected '<frames or seconds, e.g. 10 or 1.5s> <command> <argument>'");
            if (parts[1] is not ("key" or "text" or "move" or "click" or "press" or "release" or "rclick" or "wheel" or "scale" or "alloc" or "shot" or "quit" or "pad" or "hold" or "expect" or "wait"))
                throw new FormatException($"ui-script: line {i + 1}: unknown command '{parts[1]}'");
            if (parts[1] == "wait" && !TryParseCondition(parts[2], out _, out _, out _))
                throw new FormatException($"ui-script: line {i + 1}: expected 'wait <UI part, with ! before it: until it is gone> [<most seconds, e.g. 5s>]'");
            steps.Add(new Step(frames, seconds, parts[1], parts[2].Trim(), i + 1));
        }
        return new UiScript(steps);
    }

    private static bool TryParseWait(string text, out int frames, out double seconds)
    {
        frames = -1;
        seconds = 0;
        if (text.EndsWith('s'))
            return double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) && seconds >= 0;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out frames);
    }

    private static bool TryParseCondition(string argument, out string part, out bool gone, out double limit)
    {
        var parts = argument.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        gone = parts[0].StartsWith('!');
        part = gone ? parts[0][1..] : parts[0];
        limit = DefaultWaitLimit;
        if (part.Length == 0 || parts.Length > 2)
            return false;
        return parts.Length == 1 || (TryParseWait(parts[1], out var frames, out limit) && frames < 0);
    }

    /// <summary>
    /// Queues the input of the steps that are due; returns the screenshot file asked for this frame, if any. Call before
    /// <see cref="Window.PumpEvents"/> with the loop's frame number and the seconds since the run started.
    /// </summary>
    public string? Run(int frame, double runSeconds, Window window, ToolsHost? tools, GameMenu? menu = null)
    {
        _menu = menu;
        _clock += Math.Min(runSeconds - _previousSeconds, MaxFrameSeconds);
        _previousSeconds = runSeconds;
        var seconds = _clock;
        window.OnlyPushedInput = true;
        if (_mouseUsed)
            window.PushMouseMove(_mouse.X, _mouse.Y);
        for (var i = _later.Count - 1; i >= 0; i--)
        {
            if (_later[i].Frame > frame)
                continue;
            _later[i].Input();
            _later.RemoveAt(i);
        }
        MeasureAllocation(tools);
        string? shot = null;
        for (; _next < _steps.Count; _next++)
        {
            var step = _steps[_next];
            var due = step.WaitFrames >= 0 ? frame - _lastFrame >= step.WaitFrames : seconds - _lastSeconds >= step.WaitSeconds;
            // A screenshot shows the frame as it was when asked for: later steps wait for the next frame.
            if (!due || shot != null)
                break;
            if (step.Command == "wait" && !ConditionMet(step, runSeconds, tools))
                break;
            _lastFrame = frame;
            _lastSeconds = seconds;
            Console.WriteLine($"ui-script: frame {frame}: {step.Command} {step.Argument}");
            switch (step.Command)
            {
                case "quit":
                    Quit = true;
                    break;
                case "key":
                    if (!window.PushKey(step.Argument, true))
                        Fail(step, $"unknown key '{step.Argument}'");
                    else
                        _later.Add((frame + HoldFrames, () => window.PushKey(step.Argument, false)));
                    break;
                case "hold":
                    Hold(step, window);
                    break;
                case "text":
                    window.PushText(step.Argument);
                    break;
                case "pad":
                    if (!Pad(step.Argument))
                        Fail(step, $"'{step.Argument}' is not '<pad control> <x>[,<y>]' or 'unplug'");
                    break;
                case "shot":
                    shot = step.Argument;
                    break;
                case "wait":
                    break;
                case "expect":
                    if ((menu?.Screen ?? "none") != step.Argument)
                        Fail(step, $"the screen on top is {menu?.Screen ?? "none"}, not {step.Argument}");
                    break;
                case "wheel":
                case "scale":
                case "alloc":
                    Number(step, tools);
                    break;
                default:
                    Mouse(step, frame, window, tools);
                    break;
            }
        }
        return shot;
    }

    // Also true when the time is up, which fails the step. Real time: the script clock runs slower than it in slow frames.
    private bool ConditionMet(Step step, double runSeconds, ToolsHost? tools)
    {
        TryParseCondition(step.Argument, out var part, out var gone, out var limit);
        if (_waitStart < 0)
            _waitStart = runSeconds;
        var waited = runSeconds - _waitStart;
        if (TryResolve(part, tools, out _) == gone)
        {
            if (waited < limit)
                return false;
            Fail(step, string.Create(CultureInfo.InvariantCulture, $"'{part}' is {(gone ? "still" : "not")} on screen after {limit} s"));
        }
        _waitStart = -1;
        return true;
    }

    // Both sides look at the modifiers sent with a key event; the key itself is the modifier's own.
    private void Hold(Step step, Window window)
    {
        if (_held != null)
            window.PushKey($"Left {_held}", false);
        _held = step.Argument == "none" ? null : step.Argument;
        if (_held != null && !window.PushKey($"{_held}+Left {_held}", true))
            Fail(step, $"'{_held}' is not Ctrl, Shift, Alt or none");
    }

    private bool Pad(string argument)
    {
        if (argument == "unplug")
        {
            _pad?.Dispose();
            _pad = null;
            return true;
        }
        var parts = argument.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
            return false;
        var numbers = parts[1].Split(',');
        var y = 0f;
        if (numbers.Length > 2 || !float.TryParse(numbers[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
            return false;
        if (numbers.Length == 2 && !float.TryParse(numbers[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y))
            return false;
        _pad ??= new VirtualGamepad("ui-script");
        return _pad.Set(parts[0], new Vector2(x, y));
    }

    private void Mouse(Step step, int frame, Window window, ToolsHost? tools)
    {
        if (!TryResolve(step.Argument, tools, out var position))
        {
            Fail(step, $"'{step.Argument}' is neither x,y nor a UI part on screen");
            return;
        }
        _mouse = position;
        _mouseUsed = true;
        window.PushMouseMove(position.X, position.Y);
        switch (step.Command)
        {
            case "click":
                _later.Add((frame + HoverFrames, () => window.PushMouseButton(position.X, position.Y, true)));
                _later.Add((frame + HoverFrames + HoldFrames, () => window.PushMouseButton(position.X, position.Y, false)));
                break;
            case "press":
            case "release":
                window.PushMouseButton(position.X, position.Y, step.Command == "press");
                break;
            case "rclick":
                tools?.PushMouse(position, true, 0f);
                _later.Add((frame + HoldFrames, () => tools?.PushMouse(position, false, 0f)));
                break;
        }
    }

    private void Number(Step step, ToolsHost? tools)
    {
        if (!float.TryParse(step.Argument, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            Fail(step, $"'{step.Argument}' is not a number");
            return;
        }
        switch (step.Command)
        {
            case "wheel":
                tools?.PushMouse(_mouse, false, number);
                break;
            case "scale":
                tools?.OverrideScale(number);
                _menu?.OverrideScale(number);
                break;
            default:
                _allocationFrames = _allocationLeft = (int)number;
                _allocationSum = _allocationMost = _menuAllocationSum = _menuAllocationMost = 0;
                break;
        }
    }

    /// <summary>Adds up the last frame's allocation while an <c>alloc</c> step measures, and prints the result at its end.</summary>
    private void MeasureAllocation(ToolsHost? tools)
    {
        if (_allocationLeft == 0)
            return;
        _allocationLeft--;
        if (_menu != null)
        {
            _menuAllocationSum += _menu.LastFrameAllocation;
            _menuAllocationMost = Math.Max(_menuAllocationMost, _menu.LastFrameAllocation);
            if (_allocationLeft == 0)
                Console.WriteLine($"ui-script: menu alloc: {_menuAllocationSum} bytes in {_allocationFrames} frames, at most {_menuAllocationMost} in one");
        }
        if (tools == null)
            return;
        _allocationSum += tools.LastFrameAllocation;
        _allocationMost = Math.Max(_allocationMost, tools.LastFrameAllocation);
        if (_allocationLeft == 0)
            Console.WriteLine($"ui-script: alloc: {_allocationSum} bytes in {_allocationFrames} frames, at most {_allocationMost} in one");
    }

    private bool TryResolve(string argument, ToolsHost? tools, out Vector2 position)
    {
        position = default;
        var parts = argument.Split(',');
        if (parts.Length == 2 && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
        {
            position = new Vector2(x, y);
            return true;
        }
        const string menu = "menu.";
        // In the editor "menu." are the menus of its bar, unless the game runs there and its open screen has that control.
        if (_menu != null && argument.StartsWith(menu, StringComparison.Ordinal) && _menu.TryGetAnchor(argument[menu.Length..], out position))
            return true;
        if (tools == null)
            return false;
        var at = argument.LastIndexOf('@');
        if (at < 0)
            return tools.TryGetAnchor(argument, out position);
        if (!TryResolve(argument[(at + 1)..], null, out var offset) || !tools.TryGetAnchor(argument[..at], out position))
            return false;
        position += offset;
        return true;
    }

    private void Fail(Step step, string message)
    {
        Failures++;
        Console.Error.WriteLine($"error: ui-script: line {step.Line}: {message}");
    }
}
