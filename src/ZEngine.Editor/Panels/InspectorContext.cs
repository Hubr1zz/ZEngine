using System.Globalization;
using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>What an <see cref="IInspector"/> shows differently from the automatic inspector.</summary>
public readonly record struct InspectorField
{
    /// <summary>Instead of the name of the field.</summary>
    public string? Label { get; init; }

    /// <summary>Greys it out and tells why.</summary>
    public string? DisabledReason { get; init; }

    /// <summary>Red outline and this text below the widget.</summary>
    public string? Error { get; init; }

    /// <summary>An asset or entity field without a value: what holds then.</summary>
    public string? Empty { get; init; }

    /// <summary>A number: the ends of the bar, where the component has no limits of its own.</summary>
    public UiRange? Range { get; init; }
}

/// <summary>
/// What an <see cref="IInspector"/> draws with: the component of the selected entity, its fields with everything the
/// automatic inspector gives them (<c>@tuned</c> dot, prefab override, range, unit), and setters that are undoable.
/// </summary>
public sealed class InspectorContext
{
    /// <summary>A field as the inspector keeps it between changes of the scene.</summary>
    private sealed class FieldRow(ComponentField field)
    {
        public readonly ComponentField Field = field;
        public readonly string[] Options = [.. field.Options];
        public string Text = "";
        public UiField Look;
        public Vector4 Value;
        public Vector4 Standard;
        public string? Reference;
    }

    private readonly Dictionary<string, FieldRow> _rows = new(StringComparer.Ordinal);
    private readonly List<FieldRow> _order = [];
    private readonly IAssetSource _assets;
    private readonly IAssetSource _entities;

    internal InspectorContext(EditorContext editor, IAssetSource assets, IAssetSource entities, ComponentType type)
    {
        Editor = editor;
        Type = type;
        _assets = assets;
        _entities = entities;
        foreach (var field in type.Fields)
        {
            var row = new FieldRow(field);
            _rows.Add(field.Name, row);
            _order.Add(row);
        }
    }

    public EditorContext Editor { get; }

    public Ui Ui { get; internal set; } = null!;

    public ComponentType Type { get; }

    /// <summary>The entity shown; with several selected the last picked one, and changes go to all that have the component.</summary>
    public ComposedEntity Entity { get; private set; } = null!;

    /// <summary>The component as a struct.</summary>
    public T Get<T>() where T : struct => Entity.Get<T>();

    /// <summary>The value of a field as scene text.</summary>
    public string Text(string field) => Row(field).Text;

    /// <summary>All fields, the way the automatic inspector draws them.</summary>
    public void Fields()
    {
        foreach (var row in _order)
            Draw(row, default);
    }

    /// <summary>One field the way the automatic inspector draws it.</summary>
    /// <param name="disabledReason">Greys it out and tells why.</param>
    public void Field(string field, string? disabledReason = null) => Draw(Row(field), new InspectorField { DisabledReason = disabledReason });

    /// <summary>One field with a look of its own. Returns the asset under the mouse in the field's open list, for a preview; else null.</summary>
    public string? Field(string field, in InspectorField look) => Draw(Row(field), look).Pointed;

    /// <summary>Sets a field of every selected entity with this component, as scene text.</summary>
    public void Set(string field, string text) => Change(Row(field), _ => text);

    /// <summary>Sets a field from a number.</summary>
    public void Set(string field, float value) => Set(field, FieldText.Format(value));

    /// <summary>Sets the fields in which <paramref name="component"/> differs from now.</summary>
    public void Set<T>(T component) where T : struct
    {
        var ids = Targets();
        Editor.Preview($"{Entity.Id}.{Type.Id}", EditorApp.NameFor($"改 {EditorIcons.Title(Type)}", ids), edit =>
        {
            foreach (var id in ids)
                edit.Set(id, component);
        });
    }

    internal void Show(ComposedEntity entity)
    {
        Entity = entity;
        var source = entity.Source.Source;
        var inPrefab = source.Prefab != null && Editor.Document.Prefabs.Expand(source.Prefab.Text).Find(entity.Source.Child)?.Has(Type.Id) == true;
        foreach (var row in _order)
        {
            var name = row.Field.Name;
            if (!entity.Source.Values.TryGetValue(new FieldPath("", Type.Id, name), out var value))
                continue;
            row.Text = value.Text;
            Parse(row.Field.Kind, value.Text, out row.Value);
            Parse(row.Field.Kind, row.Field.DefaultText, out row.Standard);
            row.Reference = value.Text == EntityRef.None ? null : value.Text;
            var overridden = inPrefab && source.Values.ContainsKey(new FieldPath(entity.Source.Child, Type.Id, name));
            row.Look = new UiField(name) { Tooltip = row.Field.Hint, Mark = value.Tuned ? UiMark.Tuned : UiMark.Unmarked, Overridden = overridden };
        }
    }

    private FieldRow Row(string field) => _rows.TryGetValue(field, out var row) ? row : throw new ArgumentException($"component '{Type.Id}' has no field '{field}'", nameof(field));

    private UiEdit Draw(FieldRow row, in InspectorField own)
    {
        var name = row.Field.Name;
        var look = row.Look with { DisabledReason = own.DisabledReason, Error = own.Error };
        if (own.Label != null)
            look = look with { Label = own.Label, Id = name };
        var edit = DrawValue(row, look, own);
        Ui.Anchor(Names.Field(name));
        if (edit.MarkToggled)
            ToggleTuned(row);
        if (edit.Reverted)
            Revert(name);
        if (edit.Applied)
            Apply(name);
        return edit;
    }

    // Methods of their own: a lambda in Draw would allocate its captures every frame.
    private void Revert(string name) => Each($"恢复 {name}", (change, id) => change.Revert(id, Type.Id, name));

    private void Apply(string name) => Editor.Edit($"应用 {name} 到预制体", change => change.Apply(Entity.Id, Type.Id, name));

    private UiEdit DrawValue(FieldRow row, in UiField look, in InspectorField own) => row.Field.Kind switch
    {
        FieldKind.Bool => DrawBool(row, look),
        FieldKind.Int => DrawInt(row, look),
        FieldKind.Float => DrawFloat(row, look, own.Range),
        FieldKind.Vector2 => DrawVector2(row, look),
        FieldKind.Vector3 or FieldKind.Color => DrawVector3(row, look),
        FieldKind.Enum => DrawEnum(row, look),
        FieldKind.Asset => DrawReference(row, look, row.Field.AssetExtensions, _assets, own.Empty),
        FieldKind.Entity => DrawReference(row, look, "entity", _entities, own.Empty),
        _ => DrawText(row, look),
    };

    private UiEdit DrawBool(FieldRow row, in UiField look)
    {
        var value = row.Value.X != 0f;
        var edit = Ui.Toggle(look, ref value, row.Standard.X != 0f);
        if (edit.Changed)
            Set(row.Field.Name, FieldText.Format(value));
        return edit;
    }

    private UiEdit DrawInt(FieldRow row, in UiField look)
    {
        var value = (int)row.Value.X;
        var limited = IsLimited(row.Field);
        var edit = Ui.Number(look, ref value, (int)row.Standard.X, limited ? (int)row.Field.Min : 0, limited ? (int)row.Field.Max : 0);
        if (edit.Changed)
            Set(row.Field.Name, FieldText.Format((int)Clamp(row.Field, value)));
        return edit;
    }

    private UiEdit DrawFloat(FieldRow row, in UiField look, UiRange? range)
    {
        var value = row.Value.X;
        var edit = Ui.Number(look, ref value, row.Standard.X, range ?? RangeOf(row.Field, value));
        if (edit.Changed)
            Set(row.Field.Name, FieldText.Format(Clamp(row.Field, value)));
        return edit;
    }

    private UiEdit DrawVector2(FieldRow row, in UiField look)
    {
        var value = new Vector2(row.Value.X, row.Value.Y);
        var edit = Ui.Vector(look, ref value, new Vector2(row.Standard.X, row.Standard.Y), RangeOf(row.Field, 0f));
        if (edit.Changed)
            ChangeParts(row, new Vector4(value, 0f, 0f), 2);
        return edit;
    }

    private UiEdit DrawVector3(FieldRow row, in UiField look)
    {
        var value = row.Value.AsVector3();
        var standard = row.Standard.AsVector3();
        var edit = row.Field.Kind == FieldKind.Color ? Ui.Color(look, ref value, standard) : Ui.Vector(look, ref value, standard, RangeOf(row.Field, 0f));
        if (edit.Changed)
            ChangeParts(row, new Vector4(value, 0f), 3);
        return edit;
    }

    private UiEdit DrawEnum(FieldRow row, in UiField look)
    {
        var index = Array.IndexOf(row.Options, row.Text);
        var edit = Ui.Choice(look, ref index, row.Options, Array.IndexOf(row.Options, row.Field.DefaultText));
        if (edit.Changed)
            Set(row.Field.Name, row.Options[index]);
        return edit;
    }

    private UiEdit DrawReference(FieldRow row, in UiField look, string kind, IAssetSource source, string? empty)
    {
        var value = row.Reference;
        var edit = Ui.Asset(look, ref value, kind, source, empty: empty ?? "无");
        if (edit.Changed)
            Set(row.Field.Name, value ?? EntityRef.None);
        return edit;
    }

    private UiEdit DrawText(FieldRow row, in UiField look)
    {
        var value = row.Reference ?? "";
        var edit = Ui.TextLine(look, ref value);
        if (edit.Changed)
            Set(row.Field.Name, FieldText.Format(value.Trim()));
        return edit;
    }

    private static bool IsLimited(ComponentField field) => double.IsFinite(field.Min) && double.IsFinite(field.Max);

    // Without limits a drag changes big numbers faster than small ones.
    private static UiRange RangeOf(ComponentField field, float value)
    {
        if (IsLimited(field))
            return new UiRange((float)field.Min, (float)field.Max, field.Unit);
        return UiRange.Free(2, MathF.Max(MathF.Abs(value) * 0.005f, 0.01f), field.Unit);
    }

    // With several selected, only the numbers the person touched are set, so moving X keeps every Y.
    private void ChangeParts(FieldRow row, Vector4 value, int parts)
    {
        var before = row.Value;
        Change(row, text =>
        {
            Parse(row.Field.Kind, text, out var now);
            for (var i = 0; i < parts; i++)
            {
                if (value[i] != before[i])
                    now[i] = Clamp(row.Field, value[i]);
            }
            return parts == 2 ? FieldText.Format(new Vector2(now.X, now.Y)) : FieldText.Format(now.AsVector3());
        });
    }

    private void Change(FieldRow row, Func<string, string> next)
    {
        var ids = Targets();
        var path = new FieldPath("", Type.Id, row.Field.Name);
        Editor.Preview($"{Entity.Id}.{path.Key}", EditorApp.NameFor($"改 {path.Key}", ids), edit =>
        {
            foreach (var id in ids)
                edit.Set(id, Type.Id, row.Field.Name, next(edit.Scene.Find(id)!.Source.Values[path].Text));
        });
    }

    private void ToggleTuned(FieldRow row)
    {
        var name = row.Field.Name;
        var tuned = row.Look.Mark != UiMark.Tuned;
        Each(tuned ? $"标 {name} 为人调过" : $"取消 {name} 的人调标记", (edit, id) => edit.SetTuned(id, Type.Id, name, tuned));
    }

    private void Each(string name, Action<SceneEdit, string> change)
    {
        var ids = Targets();
        Editor.Edit(name, edit =>
        {
            foreach (var id in ids)
                change(edit, id);
        });
    }

    private string[] Targets() => [.. Editor.Selection.Ids.Where(id => Editor.Scene.Find(id)?.Source.Has(Type.Id) == true)];

    private static float Clamp(ComponentField field, float value) => (float)Math.Clamp(value, Math.Max(field.Min, float.MinValue), Math.Min(field.Max, float.MaxValue));

    private static void Parse(FieldKind kind, string text, out Vector4 value)
    {
        value = default;
        if (kind is FieldKind.String or FieldKind.Asset or FieldKind.Entity or FieldKind.Enum or FieldKind.UInt64)
            return;
        var index = 0;
        foreach (var range in text.AsSpan().Split(' '))
        {
            if (index < 4 && float.TryParse(text.AsSpan(range), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                value[index++] = number;
        }
    }
}

/// <summary>Entities of the open scene as references for <see cref="Ui.Asset"/>.</summary>
internal sealed class EntitySource(EditorContext editor) : IAssetSource
{
    private readonly List<UiAsset> _list = [];
    private readonly Dictionary<string, UiAsset> _byId = new(StringComparer.Ordinal);
    private int _version = -1;

    public IReadOnlyList<UiAsset> List(string kind)
    {
        Refresh();
        return _list;
    }

    public bool TryGet(string id, out UiAsset asset)
    {
        Refresh();
        return _byId.TryGetValue(id, out asset);
    }

    private void Refresh()
    {
        if (_version == editor.Document.Version)
            return;
        _version = editor.Document.Version;
        _list.Clear();
        _byId.Clear();
        foreach (var entity in editor.Scene.Entities)
        {
            var asset = new UiAsset(entity.Id, EditorIcons.Of(entity));
            _list.Add(asset);
            _byId.Add(entity.Id, asset);
        }
    }
}
