using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Platform;

/// <summary>Who gets the player's input.</summary>
public enum InputContext
{
    /// <summary>The game's actions, plus <see cref="UiActions.Menu"/>.</summary>
    Gameplay,

    /// <summary>A menu or panel is open: only <see cref="UiActions"/>; every game action reads neutral.</summary>
    Menu,
}

/// <summary>
/// The actions' state this frame: physical input (<see cref="Input"/>) through an <see cref="InputMap"/>, limited to the
/// open <see cref="Context"/>. The host gives the game's actions to the simulation and reads the menu actions itself.
/// </summary>
public sealed class ActionInput
{
    private readonly ActionState[] _states;
    private InputMap _map;
    private InputContext _context;

    private struct ActionState
    {
        public Vector2 Value;
        public bool Pressed;
        public bool Tapped;

        /// <summary>The button's controls were held at the last update, whether or not its context is open.</summary>
        public bool Held;

        /// <summary>The button was held while its context opened: it counts again only after a release.</summary>
        public bool Blocked;
    }

    public ActionInput(InputMap map)
    {
        _map = map;
        _states = new ActionState[map.Actions.Length];
    }

    /// <summary>The map in use; a hot reload replaces it with one for the same actions.</summary>
    public InputMap Map
    {
        get => _map;
        set
        {
            if (!value.Actions.SequenceEqual(_map.Actions))
                throw new ArgumentException("the new input map is for other actions", nameof(value));
            _map = value;
        }
    }

    /// <summary>The player's mouse sensitivity, negative where inverted; multiplies the map's for the game's analog actions.</summary>
    public Vector2 MouseGain { get; set; } = Vector2.One;

    /// <summary>Like <see cref="MouseGain"/> for the gamepad's sticks.</summary>
    public Vector2 StickGain { get; set; } = Vector2.One;

    /// <summary>
    /// Switching takes effect at once: actions of the closed context read neutral and forget taps. A button that is still
    /// held when its context opens does nothing until it is released (the press that closed a menu must not make the
    /// player jump); a held stick or movement key counts right away.
    /// </summary>
    public InputContext Context
    {
        get => _context;
        set
        {
            if (value == _context)
                return;
            for (var i = 0; i < _states.Length; i++)
            {
                var wasOpen = IsOpen(i, _context);
                var opens = IsOpen(i, value);
                if (wasOpen && !opens)
                    _states[i] = new ActionState { Held = _states[i].Held };
                if (!wasOpen && opens)
                    _states[i].Blocked = _states[i].Held;
            }
            _context = value;
        }
    }

    /// <summary>Reads every action; those of the closed context stay neutral. Call once per frame after the window's events.</summary>
    public void Update(Input input, double seconds)
    {
        for (var i = 0; i < _states.Length; i++)
        {
            ref var state = ref _states[i];
            var value = _map.Evaluate(i, input, (float)seconds, MouseGain, StickGain);
            var isButton = _map.Actions[i].Kind == InputKind.Button;
            state.Held = isButton && value != Vector2.Zero;
            if (!IsOpen(i, _context))
                continue;
            if (isButton)
            {
                state.Blocked &= state.Held;
                if (state.Blocked)
                    value = Vector2.Zero;
                state.Pressed = value != Vector2.Zero && state.Value == Vector2.Zero;
                state.Tapped |= state.Pressed;
            }
            state.Value = value;
        }
    }

    /// <summary>Call after simulation ticks ran: the taps they saw are used up. Frames without a tick keep them for the next one.</summary>
    public void ClearTaps()
    {
        for (var i = 0; i < _states.Length; i++)
            _states[i].Tapped = false;
    }

    /// <summary>Whether the button is held this frame.</summary>
    public bool IsDown(string id) => _states[_map.IndexOf(id, InputKind.Button)].Value != Vector2.Zero;

    /// <summary>True on the frame the button goes down; what menus react to.</summary>
    public bool WasPressed(string id) => _states[_map.IndexOf(id, InputKind.Button)].Pressed;

    /// <summary>Held, or pressed since the last <see cref="ClearTaps"/>; what the simulation's next tick gets.</summary>
    public bool IsDownOrTapped(string id)
    {
        var state = _states[_map.IndexOf(id, InputKind.Button)];
        return state.Value != Vector2.Zero || state.Tapped;
    }

    /// <summary>Value in [-1, 1].</summary>
    public float Axis(string id) => _states[_map.IndexOf(id, InputKind.Axis)].Value.X;

    /// <summary>Value inside the unit disc; x right, y up.</summary>
    public Vector2 Axis2D(string id) => _states[_map.IndexOf(id, InputKind.Axis2D)].Value;

    private bool IsOpen(int index, InputContext context)
    {
        var id = _map.Actions[index].Id;
        if (id == UiActions.Menu)
            return true;
        var isMenuAction = index >= _map.Actions.Length - UiActions.All.Length;
        return isMenuAction == (context == InputContext.Menu);
    }
}
