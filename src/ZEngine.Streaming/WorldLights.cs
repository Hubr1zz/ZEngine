using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Streaming;

/// <summary>
/// The point and spot lights of a streamed world that the game has moved, dimmed or switched off (<see cref="IPresentation.Light"/>).
/// They shine where they are now, whether or not the cell they are written in is loaded, and the indirect light follows them
/// near the camera (<see cref="GiWindow"/>). Each time the game is asked: <see cref="Begin"/>, <see cref="Set"/> for each, <see cref="End"/>;
/// a light that is not set is as in the scene text. A steady frame allocates nothing.
/// </summary>
public sealed class WorldLights(WorldContent content, TextWriter log)
{
    private sealed class Entry(Light baked, Light? glow)
    {
        public Light Baked { get; } = baked;

        public Light? Glow { get; } = glow;

        public LightChange Change { get; set; } = new();

        /// <summary>The last <see cref="Begin"/> in which it was set.</summary>
        public long Frame { get; set; }
    }

    private readonly Dictionary<string, Entry> _all = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unknown = new(StringComparer.Ordinal);

    /// <summary>Those that differ from the text, in the order they came, and their names (<see cref="Light.Name"/>).</summary>
    private readonly List<Entry> _changed = [];
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);

    /// <summary>All point and spot lights in the order of the text, and the others.</summary>
    private readonly List<Entry> _entries = [];
    private readonly List<Light> _directional = [];
    private bool _isRead;
    private long _frame;

    /// <summary>Something is other than when <see cref="TakeChanged"/> was asked last.</summary>
    private bool _isNew;

    public void Begin() => _frame++;

    public void Set(string entity, in LightChange change)
    {
        // One such value would stay in the probes for good.
        if (!float.IsFinite(change.Brightness) || !IsFinite(change.Position) || !IsFinite(change.Direction) || change.Direction == Vector3.Zero)
            throw new ArgumentException($"{entity}: a lamp cannot be changed to {change}", nameof(change));
        if (Find(entity) is not { } entry)
            return;
        entry.Frame = _frame;
        if (entry.Change == change)
            return;
        var wasChanged = _changed.Contains(entry);
        entry.Change = change;
        _isNew = true;
        if (wasChanged)
            return;
        _changed.Add(entry);
        _names.Add(entry.Baked.Name);
    }

    public void End()
    {
        for (var i = _changed.Count - 1; i >= 0; i--)
        {
            var entry = _changed[i];
            if (entry.Frame == _frame && entry.Change != new LightChange())
                continue;
            entry.Change = new LightChange();
            _names.Remove(entry.Baked.Name);
            _changed.RemoveAt(i);
            _isNew = true;
        }
    }

    internal bool TakeChanged()
    {
        var isNew = _isNew;
        _isNew = false;
        return isNew;
    }

    /// <summary>A light of a loaded cell shines from here instead.</summary>
    internal bool Replaces(in Light light) => _names.Count > 0 && _names.Contains(light.Name);

    /// <summary>Adds the changed lights that shine within view distance.</summary>
    internal void AddTo(List<(float Distance, Light Light)> lights, Vector3 camera)
    {
        foreach (var entry in _changed)
        {
            if (Now(entry) is not { } now)
                continue;
            Add(now);
            if (entry.Glow is { } glow)
            {
                // The glow keeps its distance along the beam.
                var center = now.Position + now.Direction * Vector3.Distance(glow.Position, entry.Baked.Position);
                Add(glow with { Position = center, Direction = now.Direction, Intensity = glow.Intensity * entry.Change.Brightness });
            }
        }

        void Add(in Light light)
        {
            var distance = Vector3.Distance(camera, light.Position);
            var reach = float.IsFinite(light.Range) ? light.Range : 0f;
            if (distance - reach <= content.Map.OwnerOf(light.Position).ViewDistance)
                lights.Add((distance, light));
        }
    }

    /// <summary>Writes the lights that differ, and those that do not when things move that may shade them.</summary>
    internal void WriteTo(GiWindow window)
    {
        window.Changes.Clear();
        foreach (var entry in _changed)
            window.Changes.Add(new GiLightChange(entry.Baked, Now(entry)));
        window.Lights.Clear();
        if (window.Objects.Count == 0)
            return;
        if (!_isRead)
            Read();
        window.Lights.AddRange(_directional);
        foreach (var entry in _entries)
        {
            if (!_names.Contains(entry.Baked.Name))
                window.Lights.Add(entry.Baked);
        }
    }

    private static Light? Now(Entry entry)
    {
        var change = entry.Change;
        if (change.Brightness <= 0f)
            return null;
        return entry.Baked with { Position = change.Position ?? entry.Baked.Position, Direction = Vector3.Normalize(change.Direction ?? entry.Baked.Direction), Intensity = entry.Baked.Intensity * change.Brightness };
    }

    private static bool IsFinite(Vector3? value) => value is not { } v || float.IsFinite(v.X + v.Y + v.Z);

    private Entry? Find(string entity)
    {
        if (!_isRead)
            Read();
        if (_all.TryGetValue(entity, out var entry))
            return entry;
        if (_unknown.Add(entity))
            log.WriteLine($"lights: warning: {entity} is no point or spot light of this world; its change is ignored");
        return null;
    }

    private void Read()
    {
        _isRead = true;
        foreach (var light in SceneLoader.ReadLights(content.Scene))
        {
            // The sun follows the weather and the hour (atmosphere profiles).
            if (light.Type == LightType.Directional)
            {
                _directional.Add(light);
                continue;
            }
            var id = SceneNames.IdOf(light.Name);
            if (!light.IsGlow)
                _all.Add(id, new Entry(light, null));
            else if (_all.TryGetValue(id, out var owner))
                _all[id] = new Entry(owner.Baked, light);
        }
        _entries.AddRange(_all.Values);
    }
}
