using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Platform;
using ZEngine.Render;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>
/// The picture and everything done on it: picking, box selection, transform handles, dropping assets, the component
/// gizmos, the fly camera.
/// </summary>
internal sealed class ViewportPanel
{
    public const string Id = "viewport";

    private const float ClickPoints = 4f;

    private static readonly float[] _grids = [0.25f, 0.5f, 1f];
    private static readonly string[] _gridNames = ["0.25 m", "0.5 m", "1 m"];

    private readonly EditorApp _app;
    private readonly EditorContext _editor;
    private readonly GizmoContext _gizmo = new();
    private readonly OverlayLayer _overlays;
    private readonly RegionMarks _regions;
    private readonly DebugViewMenu _views;
    private readonly List<(ComposedEntity Entity, EditorExtensions.Gizmo Gizmo, bool Selected)> _gizmos = [];
    private readonly HashSet<string> _outlined = new(StringComparer.Ordinal);
    private readonly HashSet<string> _outlinedActive = new(StringComparer.Ordinal);
    private readonly List<(string Id, Matrix4x4 World)> _moved = [];
    private readonly HashSet<string> _placing = new(StringComparer.Ordinal);
    private (int Document, int Selection, EditorExtensions? Extensions) _cached = (-1, -1, null);
    private UiViewportInput _input;
    private UiHandle _handle = UiHandle.Move;
    private bool _world = true;
    private bool _snap = true;
    private int _grid = 1;
    private float _angle = 15f;
    private SceneGesture? _transform;
    private bool _cancelled;
    private Matrix4x4 _handleStart;
    private Matrix4x4 _handleMatrix;
    private SceneGesture? _drop;
    private string _dropValue = "";
    private string? _dropId;
    private Vector3 _dropPlace;
    private Vector2? _pressedAt;
    private string? _hovered;
    private float _scale = 1f;

    public ViewportPanel(EditorApp app, EditorContext editor, EditorLocalState local)
    {
        _app = app;
        _editor = editor;
        _overlays = new OverlayLayer(editor, local);
        _regions = new RegionMarks(editor);
        _views = new DebugViewMenu(app, editor);
    }

    /// <summary>The snapping distance, also that of the fine lines on the ground.</summary>
    public float GridSpacing => _grids[_grid];

    /// <summary>The debug view chosen over the picture; null = the one of the .params.</summary>
    public DebugView? DebugView => _views.Chosen;

    /// <summary>Size in pixels the picture should have.</summary>
    public Vector2 Room { get; private set; } = new(640f, 360f);

    /// <summary>The panel is in front of its tabs; otherwise the picture need not follow.</summary>
    public bool IsVisible { get; private set; }

    /// <summary>The mouse moves something: bakes and other slow work wait.</summary>
    public bool IsDragging => _transform != null || _drop != null;

    public bool AltHeld => _input.Alt;

    public bool Looking => _input.Looking;

    /// <summary>Where the picture was in the window when it was last drawn.</summary>
    public PlayPicture Picture => new(_input.Origin, Room);

    private SceneDocument Document => _editor.Document;

    private Selection Selection => _editor.Selection;

    public void Draw(Ui ui)
    {
        _scale = ui.Scale;
        var open = true;
        using var panel = ui.DockPanel(Id, "视口", ref open, UiDockSide.Center, picture: true);
        IsVisible = panel.Visible;
        if (!panel.Visible)
        {
            CancelDrags();
            return;
        }
        if (Document.Open.Count > 1)
            DrawBreadcrumbs(ui);
        Room = ui.ViewportRoom;
        _editor.Camera.Update(Room, _app.Settings.FovDegrees, _app.ViewPose);
        _input = ui.Viewport(_app.Picture);
        // The game's menu has the mouse: a click on it must not pick or drag what lies behind.
        if (_app.GameMenuOpen)
            _input = _input with { Hovered = false, Pressed = false, Held = false, Released = false, DoubleClicked = false, ContextMenu = false, Wheel = 0f };
        ui.Anchor("viewport");
        Drop(ui);
        Refresh();
        _hovered = _input.Hovered && !IsDragging && !_input.Looking ? IconAt(_input.Mouse) : null;
        ui.BeginMarks();
        var busy = DrawMarks(ui);
        ui.EndMarks();
        DrawTools(ui);
        DrawStatus(ui);
        Pick(ui, busy);
        DrawMenu(ui);
        Shortcuts(ui);
    }

    /// <summary>Moves the camera; call after the UI of the frame.</summary>
    public void Fly(Input input, float deltaSeconds)
    {
        _regions.Update(_app.ViewPose.Position, deltaSeconds);
        var settings = _app.Settings;
        var fly = new CameraInput(Vector3.Zero, 0f, 0f, false);
        if (_input.Looking)
        {
            fly = new CameraInput(Keys(input), input.MouseDeltaX, input.MouseDeltaY, input.IsDown(Key.LeftShift));
            if (_input.Wheel != 0f)
                _editor.Camera.ChangeSpeed(_input.Wheel, settings.CameraSpeed);
        }
        else if (_input.Wheel != 0f)
            _editor.Camera.Dolly(_input.Wheel * 0.6f);
        _editor.Camera.Fly(fly, deltaSeconds, settings.CameraSpeed, settings.CameraSensitivity);
    }

    /// <summary>Adds the meshes of the selected entities to the outline.</summary>
    public void Outline(OutlinePass pass, Scene drawn)
    {
        pass.Clear();
        // The outline takes its meshes from the renderer, which has those of the streamed scene then.
        if ((_editor.IsPlaying && !_app.ShowsMarksInPlay) || _app.View.IsStreamed)
            return;
        for (var i = 0; i < drawn.InstanceOwners.Count && i < drawn.Instances.Count; i++)
        {
            if (drawn.InstanceOwners[i] is { } owner && _outlined.Contains(owner))
                pass.Add(drawn.Instances[i], _outlinedActive.Contains(owner));
        }
    }

    /// <summary>Looks at the selected entities.</summary>
    public void Focus()
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        Refresh();
        foreach (var id in _outlined)
        {
            if (Document.RegionMap?.Find(id) is { } region)
            {
                min = Vector3.Min(min, region.Min);
                max = Vector3.Max(max, region.Max);
            }
            else if (ScenePicker.TryGetBounds(_editor.Drawn, id, out var low, out var high))
            {
                min = Vector3.Min(min, low);
                max = Vector3.Max(max, high);
            }
            else if (_editor.Scene.Find(id) is { } entity)
            {
                min = Vector3.Min(min, entity.Position - new Vector3(0.5f));
                max = Vector3.Max(max, entity.Position + new Vector3(0.5f));
            }
        }
        if (min.X <= max.X)
            _editor.Camera.Focus(min, max, _app.Settings.FovDegrees);
    }

    /// <summary>Where something new goes without dragging it: on the surface in the middle of the picture.</summary>
    public Vector3 PlaceInView(float clearance)
    {
        var (origin, direction) = _editor.Camera.RayAt(_editor.Camera.Size * 0.5f);
        if (ScenePicker.Raycast(_editor.Drawn, origin, direction, out var hit) && hit.Distance < 30f)
            return Snapped(hit.Position, hit.Normal, _snap) + hit.Normal * clearance;
        return Snapped(origin + direction * 4f, Vector3.UnitY, _snap);
    }

    /// <summary>Takes back drags in progress (the scene is about to be replaced).</summary>
    public void CancelDrags()
    {
        _transform?.Dispose();
        _transform = null;
        EndDrop();
        _pressedAt = null;
    }

    // ---- drawing ---------------------------------------------------------------------------------------------

    private void DrawBreadcrumbs(Ui ui)
    {
        var clicked = ui.Breadcrumbs(_app.Crumbs);
        if (clicked >= 0)
            _app.Return(clicked);
    }

    // What the selection and the gizmos need, only computed again when the scene or the selection changed.
    private void Refresh()
    {
        var key = (Document.Version, Selection.Version, _app.Extensions);
        if (key == _cached)
            return;
        _cached = key;
        _outlined.Clear();
        _outlinedActive.Clear();
        foreach (var id in Selection.Ids)
        {
            if (_editor.Scene.Find(id) is { } entity)
                Collect(entity, id == Selection.Active);
        }
        _gizmos.Clear();
        foreach (var entity in _editor.Scene.Entities)
        {
            foreach (var gizmo in _app.Extensions.Gizmos)
            {
                if (gizmo.Applies(entity))
                    _gizmos.Add((entity, gizmo, _outlined.Contains(entity.Id)));
            }
        }
    }

    private void Collect(ComposedEntity entity, bool active)
    {
        _outlined.Add(entity.Id);
        if (active)
            _outlinedActive.Add(entity.Id);
        foreach (var child in entity.Children)
            Collect(child, active);
    }

    // One that throws is not asked again until the extensions are loaded anew.
    private void DrawGizmo(EditorExtensions.Gizmo gizmo)
    {
        if (gizmo.Broken)
            return;
        try
        {
            gizmo.Draw(_gizmo);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            gizmo.Broken = true;
            _editor.Say($"{gizmo.Name} 出错，先不画它：{e.Message}", isProblem: true);
        }
    }

    // Returns true while the mouse is on the transform handles.
    private bool DrawMarks(Ui ui)
    {
        _gizmo.BeginFrame(ui, _editor, _input, _hovered, _handle == UiHandle.Scale);
        if (!_editor.IsPlaying || _app.ShowsMarksInPlay)
        {
            _regions.Draw(ui, _gizmo);
            foreach (var (entity, gizmo, selected) in _gizmos)
            {
                _gizmo.Begin(entity, selected);
                DrawGizmo(gizmo);
            }
        }
        _overlays.Draw(ui, _app.Extensions.Overlays);
        if (_app.Tools.Nav.ShowsPicture)
            _app.Tools.Nav.DrawMarks(ui, _editor.Camera.TryProject, _app.ViewPose.Position);
        if (_input.Hovered && !_input.Looking && !IsDragging)
            _views.DrawReadout(ui, _input.Mouse);
        if (_app.TemporaryListener is { } listener && _editor.Camera.TryProject(listener, out var place))
            ui.MarkIcon(UiIcon.Listener, place, ui.Theme.Accent, selected: true);
        _gizmo.EndFrame();
        var busy = _gizmo.IsBusy;
        if (!_input.Looking && !_gizmo.IsDragging && !_app.GameMenuOpen)
            busy |= DrawHandles(ui, !busy);
        if (_pressedAt is { } from && _input.Held && Vector2.Distance(from, _input.Mouse) > ui.Points(ClickPoints))
            ui.MarkRectangle(from, _input.Mouse);
        if (_editor.IsPlaying)
            ui.MarkBorder(ui.Theme.Accent, 2f);
        return busy;
    }

    private bool DrawHandles(Ui ui, bool enabled)
    {
        if (_editor.Active is not { } active || _drop != null)
            return false;
        // Bounds of a region stay along the axes of the world.
        if (_handle == UiHandle.Rotate && active.Has<RegionComponent>())
            return false;
        var camera = _editor.Camera;
        if (_transform == null)
            _handleMatrix = SceneTransform.WithoutScale(active.World);
        var snapping = _snap != _input.Ctrl;
        var step = _handle switch
        {
            UiHandle.Move => _grids[_grid],
            UiHandle.Rotate => _angle,
            _ => 0.1f,
        };
        var matrix = _handleMatrix;
        var changed = ui.TransformHandle(camera.View, camera.Projection, ref matrix, _handle, _world, snapping ? step : 0f, enabled, out var busy, out var dragging);
        AnchorHandles(ui, active.Position);
        _cancelled &= dragging;
        if (dragging && !_cancelled && _transform == null && !Document.IsInGesture)
            BeginTransform();
        if (_transform == null)
            return busy;
        if (ui.Pressed(UiKey.Escape))
        {
            _transform.Dispose();
            _transform = null;
            _cancelled = true;
            return true;
        }
        if (changed)
        {
            _handleMatrix = matrix;
            Matrix4x4.Invert(_handleStart, out var back);
            var delta = back * matrix;
            _transform.Apply(edit =>
            {
                foreach (var (id, world) in _moved)
                    edit.SetWorld(id, world * delta);
            });
        }
        if (!dragging)
        {
            NoteMoves();
            _transform.Commit();
            _transform = null;
        }
        return true;
    }

    // Once, when it is let go: the undo step moved things to another file.
    private void NoteMoves()
    {
        if (Document.Moves is not { Count: > 0 } moves)
            return;
        var name = moves.Count == 1 ? SceneNames.NameOf(moves[0].Entity) : $"{moves.Count} 个物体";
        var to = moves.All(move => move.To == moves[0].To) ? moves[0].To : "各自的区域";
        _editor.Say($"{name} 归到 {to}");
    }

    private void BeginTransform()
    {
        _moved.Clear();
        foreach (var entity in SceneEdit.TopLevel(_editor.Scene, Selection.Ids))
            _moved.Add((entity.Id, entity.World));
        _handleStart = _handleMatrix;
        var verb = _handle switch
        {
            UiHandle.Move => "移动",
            UiHandle.Rotate => "旋转",
            _ => "缩放",
        };
        _transform = Document.Begin(EditorApp.NameFor(verb, [.. _moved.Select(moved => moved.Id)]));
    }

    // Places on the handles for UI scripts.
    private void AnchorHandles(Ui ui, Vector3 center)
    {
        if (!_editor.Camera.TryProject(center, out var middle))
            return;
        ui.MarkAnchor("handle.center", middle);
        var axes = SceneTransform.WithoutScale(_handleMatrix);
        for (var axis = 0; axis < 3; axis++)
        {
            var direction = Vector3.Zero;
            direction[axis] = 1f;
            if (!_world)
                direction = Vector3.TransformNormal(direction, axes);
            if (!_editor.Camera.TryProject(center + direction * 0.01f, out var near) || Vector2.DistanceSquared(near, middle) < 1e-6f)
                continue;
            ui.MarkAnchor(axis switch { 0 => "handle.x", 1 => "handle.y", _ => "handle.z" }, middle + Vector2.Normalize(near - middle) * ui.Points(55f));
        }
    }

    private void DrawTools(Ui ui)
    {
        using var corner = ui.ViewportCorner("##handles");
        if (!corner.Visible)
            return;
        HandleButton(ui, UiHandle.Move, UiIcon.Move, "移动（W）", "viewport.move");
        ui.SameRow(UiSpace.Xs);
        HandleButton(ui, UiHandle.Rotate, UiIcon.Rotate, "旋转（E）", "viewport.rotate");
        ui.SameRow(UiSpace.Xs);
        HandleButton(ui, UiHandle.Scale, UiIcon.Scale, "缩放（R）", "viewport.scale");
        ui.SameRow();
        if (ui.Button(_world ? "世界" : "本地", UiButtonKind.Quiet, UiIcon.World, "手柄沿世界轴还是物体自己的轴"))
            _world = !_world;
        ui.Anchor("viewport.space");
        ui.SameRow();
        if (ui.IconButton(UiIcon.Snap, "吸附到网格；拖动时按住 Ctrl 临时切换", _snap))
            _snap = !_snap;
        ui.Anchor("viewport.snap");
        ui.SameRow(UiSpace.Xs);
        DrawGridMenu(ui);
        ui.SameRow();
        _views.Draw(ui);
        if (Document.World == null)
            return;
        ui.SameRow();
        if (ui.IconButton(UiIcon.Region, "显示区域的边界、名字和通路", _regions.Visible))
            _regions.Visible = !_regions.Visible;
        ui.Anchor("viewport.regions");
        if (_regions.CurrentName is not { } region)
            return;
        ui.SameRow();
        ui.AlignToFields();
        ui.Text(region, _regions.JustEntered ? UiTone.Accent : UiTone.Secondary);
        ui.Tooltip("相机所在的区域");
    }

    private void DrawGridMenu(Ui ui)
    {
        using var menu = ui.Menu(_gridNames[_grid], UiIcon.None, "格距");
        if (!menu.Visible)
            return;
        for (var i = 0; i < _grids.Length; i++)
        {
            if (ui.MenuItem(_gridNames[i], i == _grid))
                _grid = i;
        }
        ui.Line();
        ui.Muted("旋转每格 15°，缩放每格 0.1");
    }

    private void HandleButton(Ui ui, UiHandle handle, UiIcon icon, string tooltip, string anchor)
    {
        if (ui.IconButton(icon, tooltip, _handle == handle))
            _handle = handle;
        ui.Anchor(anchor);
    }

    private void DrawStatus(Ui ui)
    {
        var text = _app.LightText;
        var listener = _app.ListenerText;
        if (text == null && listener == null)
            return;
        var width = 0f;
        if (text != null)
            width += ui.WidthOf(text);
        if (listener != null)
            width += ui.FieldHeight + (text == null ? 0f : ui.Gap(UiSpace.Sm));
        using var corner = ui.ViewportCorner("##status", width);
        if (!corner.Visible)
            return;
        if (text != null)
        {
            ui.AlignToFields();
            ui.Text(text, _app.LightProblem ? UiTone.Warning : UiTone.Muted);
            ui.Tooltip(_app.LightTooltip);
        }
        if (listener == null)
            return;
        if (text != null)
            ui.SameRow();
        ui.IconButton(UiIcon.Listener, listener, _app.TemporaryListener != null);
        ui.Anchor("viewport.listener");
    }

    private void DrawMenu(Ui ui)
    {
        if (_input.ContextMenu && Hit(_input.Mouse) is { } id && !Selection.Contains(id))
            Selection.Set(id);
        using var menu = ui.ContextMenu("##viewport.menu", _input.ContextMenu);
        if (menu.Visible)
            _app.DrawObjectMenu(ui);
    }

    private void Shortcuts(Ui ui)
    {
        // While the game runs or the camera turns, letters belong to them.
        if (_editor.IsPlaying || _input.Looking || !(ui.PanelFocused || _input.Hovered))
            return;
        if (ui.Pressed(UiKey.W))
            _handle = UiHandle.Move;
        if (ui.Pressed(UiKey.E))
            _handle = UiHandle.Rotate;
        if (ui.Pressed(UiKey.R))
            _handle = UiHandle.Scale;
    }

    private static Vector3 Keys(Input input)
    {
        var move = Vector3.Zero;
        if (input.IsDown(Key.D))
            move.X += 1f;
        if (input.IsDown(Key.A))
            move.X -= 1f;
        if (input.IsDown(Key.E))
            move.Y += 1f;
        if (input.IsDown(Key.Q))
            move.Y -= 1f;
        if (input.IsDown(Key.W))
            move.Z += 1f;
        if (input.IsDown(Key.S))
            move.Z -= 1f;
        return move;
    }

    // ---- picking ---------------------------------------------------------------------------------------------

    private void Pick(Ui ui, bool busy)
    {
        if (_input.Alt && _input.Pressed)
        {
            var (origin, direction) = _editor.Camera.RayAt(_input.Mouse);
            if (ScenePicker.Raycast(_editor.Drawn, origin, direction, out var hit))
                _app.PlaceListener(hit.Position + hit.Normal * 1.5f * MathF.Max(hit.Normal.Y, 0.2f));
            return;
        }
        if (_input.Pressed && !busy && !IsDragging)
            _pressedAt = _input.Mouse;
        if (_pressedAt is not { } from || !_input.Released)
            return;
        _pressedAt = null;
        if (Vector2.Distance(from, _input.Mouse) <= ui.Points(ClickPoints))
            Click(Hit(_input.Mouse));
        else
            SelectBox(Vector2.Min(from, _input.Mouse), Vector2.Max(from, _input.Mouse));
    }

    private void Click(string? id)
    {
        if (id == null)
        {
            if (!_input.Shift && !_input.Ctrl)
                Selection.Clear();
            return;
        }
        if (_input.Ctrl)
            Selection.Remove(id);
        else if (_input.Shift)
            Selection.Add(id);
        else
            Selection.Set(id);
    }

    // The entity at a pixel: icons first, then meshes. Of a prefab instance the whole first, a part when it is selected already.
    private string? Hit(Vector2 pixel)
    {
        var owner = IconAt(pixel);
        if (owner == null)
        {
            var (origin, direction) = _editor.Camera.RayAt(pixel);
            if (ScenePicker.Raycast(_editor.Drawn, origin, direction, out var hit))
                owner = hit.Owner;
        }
        return owner == null ? null : Whole(owner);
    }

    private string Whole(string owner)
    {
        var whole = SceneNames.FileEntityOf(owner);
        if (_editor.Scene.Find(whole) == null)
            return owner;
        if (Selection.Count == 1 && (Selection.Active == whole || (Selection.Active!.StartsWith(whole, StringComparison.Ordinal) && Selection.Active.Length > whole.Length && Selection.Active[whole.Length] == '.')))
            return owner;
        return whole;
    }

    private string? IconAt(Vector2 pixel)
    {
        string? found = null;
        var nearest = float.MaxValue;
        var radius = Ui.MarkIconRadius * _scale;
        foreach (var (id, position, depth) in _gizmo.Icons)
        {
            if (depth >= nearest || Vector2.Distance(position, pixel) > radius)
                continue;
            nearest = depth;
            found = id;
        }
        return found;
    }

    private void SelectBox(Vector2 min, Vector2 max)
    {
        var found = new List<string>();
        var drawn = _editor.Drawn;
        for (var i = 0; i < drawn.InstanceOwners.Count; i++)
        {
            if (drawn.InstanceOwners[i] is not { } owner)
                continue;
            var low = new Vector3(float.MaxValue);
            var high = new Vector3(float.MinValue);
            ScenePicker.AddBounds(drawn, i, ref low, ref high);
            if (_editor.Camera.TryProject((low + high) * 0.5f, out var center) && Inside(center, min, max))
                found.Add(SceneNames.FileEntityOf(owner));
        }
        foreach (var (id, position, _) in _gizmo.Icons)
        {
            if (Inside(position, min, max))
                found.Add(SceneNames.FileEntityOf(id));
        }
        var ids = found.Distinct(StringComparer.Ordinal).Where(id => _editor.Scene.Find(id) != null).ToArray();
        if (_input.Ctrl)
            ids = [.. Selection.Ids.Except(ids)];
        else if (_input.Shift)
            ids = [.. Selection.Ids.Union(ids)];
        Selection.Set(ids);
    }

    private static bool Inside(Vector2 point, Vector2 min, Vector2 max) => point.X >= min.X && point.Y >= min.Y && point.X <= max.X && point.Y <= max.Y;

    // ---- dropping assets -------------------------------------------------------------------------------------

    // The thing follows the mouse along the surfaces from the moment it enters the picture; letting go keeps it.
    private void Drop(Ui ui)
    {
        var dropped = ui.DropTarget(AssetPanel.DragKind, out var value, out var hovering, outline: false);
        if (!hovering)
        {
            EndDrop();
            return;
        }
        if (_drop != null && _dropValue != value)
            EndDrop();
        if (_drop == null)
        {
            if (_app.Assets.NameOf(value) is not { } name || Document.IsInGesture || Document.ReadOnlyReason != null)
                return;
            _drop = Document.Begin($"放置 {name}");
            _dropValue = value;
            _dropId = null;
        }
        MoveDrop(value, _input.Mouse, _snap != _input.Ctrl);
        if (!dropped)
            return;
        if (_dropId != null)
            _drop.Commit();
        else
            _drop.Dispose();
        _drop = null;
        _placing.Clear();
        ui.FocusPanel(Id);
    }

    /// <summary>Puts an asset where the middle of the picture points, as one undo step.</summary>
    public void PlaceInMiddle(string value)
    {
        _editor.Commit();
        if (_app.Assets.NameOf(value) is not { } name || Document.IsInGesture || Document.ReadOnlyReason != null)
            return;
        _drop = Document.Begin($"放置 {name}");
        _dropValue = value;
        _dropId = null;
        MoveDrop(value, _editor.Camera.Size * 0.5f, _snap);
        // Once it is drawn its size is known and it can rest on the surface.
        _app.ShowChanges();
        MoveDrop(value, _editor.Camera.Size * 0.5f, _snap);
        if (_dropId != null)
            _drop.Commit();
        EndDrop();
    }

    private void MoveDrop(string value, Vector2 pixel, bool snapping)
    {
        var (origin, direction) = _editor.Camera.RayAt(pixel);
        var clearance = _app.Assets.ClearanceOf(value);
        Vector3 place;
        if (ScenePicker.Raycast(_editor.Drawn, origin, direction, out var hit, _placing))
            place = Snapped(hit.Position, hit.Normal, snapping) + hit.Normal * (clearance > 0f ? clearance : Standoff(hit.Normal));
        else if (direction.Y < -0.05f && origin.Y / -direction.Y is > 0f and < 60f)
            place = Snapped(origin + direction * (origin.Y / -direction.Y), Vector3.UnitY, snapping) + Vector3.UnitY * (clearance > 0f ? clearance : Standoff(Vector3.UnitY));
        else
            place = Snapped(origin + direction * 5f, Vector3.UnitY, snapping);
        if (_dropId != null && Vector3.DistanceSquared(place, _dropPlace) < 1e-8f)
            return;
        _dropPlace = place;
        string? id = null;
        if (_drop!.Apply(edit => id = _app.Assets.Place(edit, value, Matrix4x4.CreateTranslation(place))) && id != null)
        {
            _dropId = id;
            Selection.Set(id);
        }
        _placing.Clear();
        if (_dropId != null && _editor.Scene.Find(_dropId) is { } entity)
            AddTree(entity);
    }

    private void AddTree(ComposedEntity entity)
    {
        _placing.Add(entity.Id);
        foreach (var child in entity.Children)
            AddTree(child);
    }

    // How far its origin must stay from the surface so the meshes rest on it; known once it was drawn.
    private float Standoff(Vector3 normal)
    {
        var lowest = float.MaxValue;
        var drawn = _editor.Drawn;
        for (var i = 0; i < drawn.InstanceOwners.Count; i++)
        {
            if (drawn.InstanceOwners[i] is not { } owner || !_placing.Contains(owner))
                continue;
            var instance = drawn.Instances[i];
            var mesh = drawn.Meshes[instance.MeshIndex];
            for (var corner = 0; corner < 8; corner++)
                lowest = MathF.Min(lowest, Vector3.Dot(Vector3.Transform(ScenePicker.Corner(mesh.BoundsMin, mesh.BoundsMax, corner), instance.World) - _dropPlace, normal));
        }
        return lowest == float.MaxValue ? 0f : -lowest;
    }

    private void EndDrop()
    {
        _drop?.Dispose();
        _drop = null;
        _placing.Clear();
    }

    // Snaps along the surface; across it the thing stays where the surface is.
    private Vector3 Snapped(Vector3 position, Vector3 normal, bool snapping)
    {
        if (!snapping)
            return position;
        var across = Vector3.Abs(normal);
        var step = _grids[_grid];
        for (var axis = 0; axis < 3; axis++)
        {
            if (across[axis] < 0.7f)
                position[axis] = MathF.Round(position[axis] / step) * step;
        }
        return position;
    }
}
