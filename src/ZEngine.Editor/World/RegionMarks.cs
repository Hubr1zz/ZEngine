using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>
/// The regions of the open world over the picture (docs/引擎内表现设计.md 14): bounds in a color of their own, names above
/// them, passages as a line through a dot, the view distance of the selected region. While a drag takes something over a
/// border, the region it goes to and the thing itself say so in orange.
/// </summary>
internal sealed class RegionMarks
{
    private const float FaceOpacity = 0.05f;
    private const float PassageDot = 5f;
    private const float BandOpacity = 0.55f;

    /// <summary>Steps a transition band is drawn in; each runs from color to color by itself.</summary>
    private const int BandSteps = 6;

    /// <summary>How long the name of the region the camera entered stays highlighted (s).</summary>
    private const double EnteredSeconds = 1.0;

    private sealed record Shown(ComposedEntity Entity, Region Region, string Label);

    private readonly EditorContext _editor;
    private readonly List<Shown> _regions = [];
    private readonly HashSet<string> _targets = new(StringComparer.Ordinal);
    private ComposedScene? _scene;
    private IReadOnlyList<RegionChange> _moves = [];
    private string? _entered;
    private double _time;
    private double _enteredAt = double.NegativeInfinity;

    public RegionMarks(EditorContext editor)
    {
        _editor = editor;
    }

    /// <summary>The 区域 button of the toolbar.</summary>
    public bool Visible { get; set; } = true;

    /// <summary>The region the camera is in, or null outside all.</summary>
    public string? CurrentName { get; private set; }

    /// <summary>The camera came into <see cref="CurrentName"/> a moment ago.</summary>
    public bool JustEntered => _time - _enteredAt < EnteredSeconds;

    private SceneDocument Document => _editor.Document;

    public void Update(Vector3 camera, double seconds)
    {
        _time += seconds;
        Refresh();
        CurrentName = Document.RegionMap?.RegionAt(camera)?.Name;
        if (CurrentName == _entered)
            return;
        _entered = CurrentName;
        _enteredAt = _time;
    }

    /// <summary>Draws between <c>BeginFrame</c> and <c>EndFrame</c> of <paramref name="gizmo"/>.</summary>
    public void Draw(Ui ui, GizmoContext gizmo)
    {
        if (Document.World is not { } world || Document.RegionMap == null)
            return;
        Refresh();
        NoteMoves();
        if (Visible)
        {
            foreach (var shown in _regions)
                DrawRegion(ui, gizmo, shown);
            for (var i = 0; i < world.Passages.Count; i++)
                DrawPassage(ui, gizmo, world.Passages[i]);
        }
        DrawBands(ui);
        for (var i = 0; i < _moves.Count; i++)
            DrawMove(ui, _moves[i]);
    }

    private void Refresh()
    {
        var scene = _editor.Scene;
        if (_scene == scene)
            return;
        _scene = scene;
        _regions.Clear();
        foreach (var region in Document.RegionMap?.Regions ?? [])
            _regions.Add(new Shown(scene.Find(region.Id)!, region, region.FarOnly ? $"{region.Name}（远景）" : region.Name));
    }

    private void NoteMoves()
    {
        if (ReferenceEquals(_moves, Document.Moves))
            return;
        _moves = Document.Moves;
        _targets.Clear();
        foreach (var move in _moves)
            _targets.Add(move.To);
    }

    private void DrawRegion(Ui ui, GizmoContext gizmo, Shown shown)
    {
        var (entity, region, label) = shown;
        var selected = _editor.Selection.Contains(entity.Id);
        var isTarget = _targets.Contains(region.Name);
        var color = isTarget ? ui.Theme.Warning : ui.Theme.DataColor(region.Name);
        gizmo.Begin(entity, selected);
        var size = region.Max - region.Min;
        // Solid when it loads like a place; dashed when only its picture does.
        gizmo.Box(size, color, dashed: region.FarOnly);
        gizmo.BoxFaces(size, color with { W = isTarget ? FaceOpacity * 2f : FaceOpacity });
        if (selected)
        {
            gizmo.Box(size + new Vector3(2f * region.ViewDistance), color with { W = color.W * 0.5f }, dashed: true);
            gizmo.SizeHandles("region", "size", size / gizmo.Scale, color, scaled: true);
        }
        var above = new Vector3(0f, size.Y * 0.5f, 0f);
        gizmo.Icon(UiIcon.Region, color, above);
        gizmo.Label(label, above, isTarget ? UiTone.Warning : UiTone.Primary);
    }

    // Where the palettes of the selected regions run into those of their neighbors: around the opening or wall between
    // them, from the color of one to that of the other.
    private void DrawBands(Ui ui)
    {
        var palettes = _editor.Drawn.RegionPalettes;
        for (var i = 0; i < palettes.Faces.Count; i++)
        {
            var face = palettes.Faces[i];
            var (a, b) = (palettes.Regions[face.A], palettes.Regions[face.B]);
            if (Find(a) is not { } first || Find(b) is not { } second)
                continue;
            if (_editor.Selection.Contains(first.Entity.Id) || _editor.Selection.Contains(second.Entity.Id))
                DrawBand(ui, face, a, _editor.RegionPalettes.Of(first.Region.Id).Main, _editor.RegionPalettes.Of(second.Region.Id).Main);
        }
    }

    private void DrawBand(Ui ui, in PaletteBorder face, PaletteRegion inside, Vector4 from, Vector4 to)
    {
        var axis = 0;
        while (axis < 2 && face.Max[axis] > face.Min[axis])
            axis++;
        var across = Vector3.Zero;
        // From the region whose face it is outward.
        across[axis] = face.Min[axis] > (inside.Min[axis] + inside.Max[axis]) * 0.5f ? face.HalfWidth : -face.HalfWidth;
        Span<Vector3> corners = [face.Min, face.Min, face.Max, face.Max];
        corners[1][(axis + 1) % 3] = face.Max[(axis + 1) % 3];
        corners[3][(axis + 1) % 3] = face.Min[(axis + 1) % 3];
        for (var side = 0; side < 4; side++)
        {
            DrawBandEdge(ui, corners[side] - across, corners[(side + 1) % 4] - across, from);
            DrawBandEdge(ui, corners[side] + across, corners[(side + 1) % 4] + across, to);
            for (var step = 0; step < BandSteps; step++)
            {
                var near = step / (float)BandSteps;
                var far = (step + 1) / (float)BandSteps;
                var (low, high) = (across * (near * 2f - 1f), across * (far * 2f - 1f));
                var (start, end) = (corners[side], corners[(side + 1) % 4]);
                if (_editor.Camera.TryProject(start + low, end + low, out var a, out var b) && _editor.Camera.TryProject(start + high, end + high, out var d, out var c))
                    ui.MarkGradient(a, b, c, d, Mixed(from, to, near), Mixed(from, to, far));
            }
        }
    }

    private void DrawBandEdge(Ui ui, Vector3 start, Vector3 end, Vector4 color)
    {
        if (_editor.Camera.TryProject(start, end, out var a, out var b))
            ui.MarkLine(a, b, color);
    }

    // As the picture mixes them (RegionPalettes): smoothstep, half and half on the face.
    private static Vector4 Mixed(Vector4 from, Vector4 to, float t) => Vector4.Lerp(from, to, t * t * (3f - 2f * t)) with { W = BandOpacity };

    private Shown? Find(PaletteRegion region)
    {
        foreach (var shown in _regions)
        {
            if (shown.Region.Name == region.Name)
                return shown;
        }
        return null;
    }

    private void DrawPassage(Ui ui, GizmoContext gizmo, in WorldPassage passage)
    {
        if (Find(passage.From) is not { } from || Find(passage.To) is not { } to)
            return;
        var color = ui.Theme.TextPrimary;
        gizmo.WorldLine(Toward(from, passage.Position), passage.Position, color);
        gizmo.WorldLine(passage.Position, Toward(to, passage.Position), color);
        gizmo.WorldBox(passage.Position, passage.Size, color);
        if (_editor.Camera.TryProject(passage.Position, out var place))
            ui.MarkCircle(place, PassageDot, color, filled: true);
    }

    // A third of the way into the region: long enough to see which two rooms it joins.
    private static Vector3 Toward(Region region, Vector3 passage)
    {
        var center = (region.Min + region.Max) * 0.5f;
        return Vector3.Lerp(passage, center with { Y = passage.Y }, 0.33f);
    }

    private void DrawMove(Ui ui, in RegionChange move)
    {
        if (_editor.Scene.Find(move.Entity) is not { } entity || !_editor.Camera.TryProject(entity.Position, out var place))
            return;
        // Blinks: the thing is about to change files.
        var tone = (int)(_time * 4.0) % 2 == 0 ? UiTone.Warning : UiTone.Primary;
        ui.MarkText(place + new Vector2(ui.Points(16f), -ui.Points(40f)), $"归到 {move.To}", tone);
    }

    private Region? Find(string id)
    {
        foreach (var shown in _regions)
        {
            if (shown.Region.Id == id)
                return shown.Region;
        }
        return null;
    }
}
