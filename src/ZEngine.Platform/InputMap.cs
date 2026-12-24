using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Platform;

/// <summary>
/// The table from physical controls to actions (D29), read from a <c>key = value</c> text; format in <c>docs/输入映射格式.md</c>.
/// Keys end in the whole action id, so the D17 id tools follow renames:
/// <code>
/// key.player.jump = space                 # any of several controls: "space enter"
/// pad.player.jump = south
/// key.up.player.move = up w               # direction "up" of a 2D action; left, right, down; positive, negative for 1D
/// pad.player.move = left_stick dpad
/// pad.deadzone.player.move = 0.15         # required where a stick or trigger is bound; for a button the pressure that presses it
/// pad.sensitivity.player.look = 1.5       # optional, also mouse.
/// pad.invert.player.look = y              # optional: x, y or xy, also mouse.
/// </code>
/// </summary>
public sealed class InputMap
{
    private const float MaxSensitivity = 100f;

    private static readonly Dictionary<string, (Vector2 Direction, InputKind Kind)> _directions = new(StringComparer.Ordinal)
    {
        ["up"] = (Vector2.UnitY, InputKind.Axis2D),
        ["down"] = (-Vector2.UnitY, InputKind.Axis2D),
        ["left"] = (-Vector2.UnitX, InputKind.Axis2D),
        ["right"] = (Vector2.UnitX, InputKind.Axis2D),
        ["positive"] = (Vector2.UnitX, InputKind.Axis),
        ["negative"] = (-Vector2.UnitX, InputKind.Axis),
    };

    private static InputMap? _menuDefaults;

    private readonly string _name;
    private readonly Dictionary<string, int> _indices = new(StringComparer.Ordinal);
    private readonly ActionBindings[] _bindings;

    /// <param name="Direction">What a pressed control adds to an axis; zero when the control gives the action's value itself.</param>
    private readonly record struct Binding(ControlDevice Device, Control Control, Vector2 Direction);

    private sealed class ActionBindings
    {
        public readonly List<Binding> Bindings = [];
        public float DeadZone;
        public string? AnalogKey;
        public bool HasDeadZone;

        /// <summary>Sensitivity with the sign of the inversion, by <see cref="ControlDevice"/>.</summary>
        public readonly Vector2[] Gains = [Vector2.One, Vector2.One, Vector2.One];
    }

    private InputMap(string name, ImmutableArray<InputAction> actions)
    {
        _name = name;
        Actions = [.. actions, .. UiActions.All];
        _bindings = new ActionBindings[Actions.Length];
        for (var i = 0; i < Actions.Length; i++)
        {
            if (i < actions.Length && IdAttribute.ModuleOf(Actions[i].Id) == UiActions.Module)
                throw new ArgumentException($"input action '{Actions[i].Id}': module '{UiActions.Module}' is reserved for menu actions", nameof(actions));
            if (!_indices.TryAdd(Actions[i].Id, i))
                throw new ArgumentException($"duplicate input action id '{Actions[i].Id}'", nameof(actions));
            _bindings[i] = new ActionBindings();
        }
    }

    /// <summary>The game's actions in declaration order, then <see cref="UiActions.All"/>.</summary>
    public ImmutableArray<InputAction> Actions { get; }

    /// <summary>Actions no control is bound to.</summary>
    public IEnumerable<string> UnboundActions => Actions.Where((_, i) => _bindings[i].Bindings.Count == 0).Select(action => action.Id);

    /// <summary>
    /// The menu keys every game has without saying so (<c>src/ZEngine.Platform/ui.params</c>): arrows, Enter, Esc; stick or dpad,
    /// south, east, start. A map that binds a menu action itself keeps only its own controls for it.
    /// </summary>
    public InputMap WithMenuDefaults()
    {
        var defaults = _menuDefaults ??= ReadMenuDefaults();
        for (var i = 1; i <= UiActions.All.Length; i++)
        {
            if (_bindings[^i].Bindings.Count == 0)
                _bindings[^i] = defaults._bindings[^i];
        }
        return this;
    }

    private static InputMap ReadMenuDefaults()
    {
        const string resource = "ZEngine.Platform.ui.params";
        using var stream = typeof(InputMap).Assembly.GetManifestResourceStream(resource) ?? throw new FileNotFoundException($"embedded file '{resource}' not found");
        using var reader = new StreamReader(stream);
        if (!ParamFile.TryParse(reader.ReadToEnd(), out var file, out var error))
            throw new FormatException($"{resource}: {error}");
        return Parse(resource, file, []);
    }

    /// <summary>A map that binds nothing.</summary>
    public static InputMap Empty(ImmutableArray<InputAction> actions) => new("", actions);

    /// <summary>
    /// Reads a map for <paramref name="actions"/> (menu actions are always known). Throws <see cref="FormatException"/>
    /// starting with <c>name:line:</c> on the first unknown action, control or setting and on a control that cannot drive its action.
    /// </summary>
    public static InputMap Parse(string name, ParamFile file, ImmutableArray<InputAction> actions)
    {
        var map = new InputMap(name, actions);
        foreach (var key in file.Keys.OrderBy(file.LineOf))
        {
            file.TryGetString(key, out var value);
            map.ReadEntry(key, value, file.LineOf(key));
        }
        foreach (var bindings in map._bindings)
        {
            if (bindings.AnalogKey is { } key && !bindings.HasDeadZone)
                throw map.Error(file.LineOf(key), $"'{key}' binds a stick or trigger, so '{DeadZoneKey(key)}' must be set");
        }
        return map;
    }

    /// <summary>Index into <see cref="Actions"/>; throws when the action is unknown or not a <paramref name="kind"/>.</summary>
    public int IndexOf(string id, InputKind kind)
    {
        if (!_indices.TryGetValue(id, out var index))
            throw new ArgumentException($"unknown input action '{id}'", nameof(id));
        if (Actions[index].Kind != kind)
            throw new ArgumentException($"input action '{id}' is a {Actions[index].Kind}, not a {kind}", nameof(id));
        return index;
    }

    /// <summary>
    /// The action's value from the physical state: a button gives x = 0 or 1, an axis x in [-1, 1], a 2D axis a vector
    /// inside the unit disc. Bound controls add up, so opposite directions cancel. The player's gains multiply what the map
    /// says for analog game actions; buttons and menu actions ignore them.
    /// </summary>
    internal Vector2 Evaluate(int index, Input input, float seconds, Vector2 mouseGain, Vector2 stickGain)
    {
        var action = _bindings[index];
        var kind = Actions[index].Kind;
        var isPlayerTuned = kind != InputKind.Button && index < Actions.Length - UiActions.All.Length;
        var total = Vector2.Zero;
        foreach (var binding in action.Bindings)
        {
            var value = binding.Control.Read(input, seconds);
            if (binding.Control.NeedsDeadZone)
                value = ApplyDeadZone(value, action.DeadZone);
            if (binding.Direction != Vector2.Zero)
                value = binding.Direction * value.X;
            if (isPlayerTuned && binding.Control.IsMouseMotion)
                value *= PlayerGain(binding.Control, mouseGain);
            if (isPlayerTuned && binding.Control.IsStickMotion)
                value *= PlayerGain(binding.Control, stickGain);
            total += value * action.Gains[(int)binding.Device];
        }
        if (kind == InputKind.Button)
            return total.X > 0f ? Vector2.UnitX : Vector2.Zero;
        if (total.LengthSquared() > 1f)
            return Vector2.Normalize(total);
        return total;
    }

    // A single axis is read as x, whichever way it points.
    private static Vector2 PlayerGain(Control control, Vector2 gain) => control.IsVerticalAxis ? new Vector2(gain.Y) : gain;

    /// <summary>Radial dead zone: zero inside it, then rising from 0 to 1 at full deflection, direction kept.</summary>
    internal static Vector2 ApplyDeadZone(Vector2 value, float deadZone)
    {
        var length = value.Length();
        if (length <= deadZone)
            return Vector2.Zero;
        return value / length * MathF.Min((length - deadZone) / (1f - deadZone), 1f);
    }

    private void ReadEntry(string key, string value, int line)
    {
        var dot = key.IndexOf('.');
        if (dot < 0 || !TryParseDevice(key[..dot], out var device))
            throw Error(line, $"unknown key '{key}': expected key.<action>, mouse.<action> or pad.<action>");
        var rest = key[(dot + 1)..];
        if (_indices.TryGetValue(rest, out var direct))
        {
            Bind(direct, device, Vector2.Zero, key, value, line);
            return;
        }
        dot = rest.IndexOf('.');
        if (dot < 0 || !_indices.TryGetValue(rest[(dot + 1)..], out var index))
            throw Error(line, $"'{key}' names no known action (known: {string.Join(", ", Actions.Select(action => action.Id))})");
        var word = rest[..dot];
        if (_directions.TryGetValue(word, out var direction))
        {
            if (Actions[index].Kind != direction.Kind)
                throw Error(line, $"'{key}': '{word}' is a direction of a {direction.Kind}, but '{Actions[index].Id}' is a {Actions[index].Kind}");
            Bind(index, device, direction.Direction, key, value, line);
            return;
        }
        ReadSetting(index, device, word, key, value, line);
    }

    private void Bind(int index, ControlDevice device, Vector2 direction, string key, string value, int line)
    {
        var action = Actions[index];
        var bindings = _bindings[index];
        foreach (var name in value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Control.TryParse(device, name, out var control))
                throw Error(line, $"unknown {DeviceName(device)} control '{name}' for '{key}'{KnownNames(device)}");
            if (!Fits(control.Shape, action.Kind, direction != Vector2.Zero))
                throw Error(line, $"'{key}': '{name}' cannot drive {Describe(action, direction)}{Hint(action, direction)}");
            bindings.Bindings.Add(new Binding(device, control, direction));
            if (control.NeedsDeadZone)
                bindings.AnalogKey ??= key;
        }
    }

    private void ReadSetting(int index, ControlDevice device, string word, string key, string value, int line)
    {
        var bindings = _bindings[index];
        var isAxis = Actions[index].Kind != InputKind.Button;
        switch (word)
        {
            case "deadzone" when device == ControlDevice.Gamepad:
                bindings.DeadZone = Number(key, value, line);
                if (bindings.DeadZone is < 0f or >= 1f)
                    throw Error(line, $"'{key}' must be at least 0 and below 1, got {value}");
                bindings.HasDeadZone = true;
                return;
            case "sensitivity" when isAxis && device != ControlDevice.Keyboard:
                var sensitivity = Number(key, value, line);
                if (sensitivity is <= 0f or > MaxSensitivity)
                    throw Error(line, $"'{key}' must be above 0 and at most {MaxSensitivity}, got {value} (use invert to reverse)");
                bindings.Gains[(int)device] *= sensitivity;
                return;
            case "invert" when isAxis && device != ControlDevice.Keyboard:
                if (value is not ("x" or "y" or "xy") || Actions[index].Kind == InputKind.Axis && value != "x")
                    throw Error(line, $"'{key}' must be {(Actions[index].Kind == InputKind.Axis ? "x" : "x, y or xy")}, got '{value}'");
                bindings.Gains[(int)device] *= new Vector2(value.Contains('x') ? -1f : 1f, value.Contains('y') ? -1f : 1f);
                return;
            default:
                throw Error(line, $"'{key}': '{word}' is not a direction or setting of a {DeviceName(device)} binding of a {Actions[index].Kind} action");
        }
    }

    private static bool Fits(ControlShape shape, InputKind kind, bool isDirection)
    {
        if (kind == InputKind.Button || isDirection)
            return shape is ControlShape.Button or ControlShape.Level;
        if (kind == InputKind.Axis)
            return shape is ControlShape.Level or ControlShape.Axis;
        return shape == ControlShape.Stick;
    }

    private static string Describe(InputAction action, Vector2 direction) => direction == Vector2.Zero ? $"the {action.Kind} action '{action.Id}'" : $"one direction of '{action.Id}'";

    private static string Hint(InputAction action, Vector2 direction)
    {
        if (direction != Vector2.Zero || action.Kind == InputKind.Button)
            return " (needs a button, a trigger or one side of a stick, e.g. left_stick_up)";
        if (action.Kind == InputKind.Axis)
            return " (needs one axis or a trigger; bind buttons with positive. and negative.)";
        return " (needs a stick, dpad or mouse move; bind buttons with up., down., left. and right.)";
    }

    // The keyboard has too many names to list.
    private static string KnownNames(ControlDevice device) => device == ControlDevice.Keyboard ? " (names: docs/输入映射格式.md)" : $" (known: {string.Join(", ", Control.Names(device))})";

    private static bool TryParseDevice(string text, out ControlDevice device)
    {
        device = text switch
        {
            "mouse" => ControlDevice.Mouse,
            "pad" => ControlDevice.Gamepad,
            _ => ControlDevice.Keyboard,
        };
        return text is "key" or "mouse" or "pad";
    }

    private static string DeviceName(ControlDevice device) => device switch
    {
        ControlDevice.Keyboard => "key",
        ControlDevice.Mouse => "mouse",
        _ => "pad",
    };

    private static string DeadZoneKey(string key)
    {
        var id = key["pad.".Length..];
        var dot = id.IndexOf('.');
        if (_directions.ContainsKey(id[..dot]) && id.IndexOf('.', dot + 1) >= 0)
            id = id[(dot + 1)..];
        return $"pad.deadzone.{id}";
    }

    private float Number(string key, string value, int line)
    {
        if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !float.IsFinite(number))
            throw Error(line, $"'{key}' must be a number, got '{value}'");
        return number;
    }

    private FormatException Error(int line, string message) => new($"{_name}:{line}: {message}");
}
