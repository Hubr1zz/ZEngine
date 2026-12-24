using System.Globalization;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Tools.Kit;

namespace ZEngine.Tools;

/// <summary>The widget a parameter value gets, from the shape of its text.</summary>
internal enum TuningKind
{
    Text,
    Number,
    Vector,
    Color,
}

/// <summary>One key as the tuning panel shows it, worked out once per change instead of every frame.</summary>
internal sealed record TuningRow(string Key, string Anchor, UiField Field, TuningKind Kind, string Text, string FileText, Vector3 Numbers, Vector3 FileNumbers, int Decimals, float Speed);

/// <summary>The keys with the same first segment.</summary>
internal sealed record TuningGroup(string Name, string Anchor, List<TuningRow> Rows, int Edited);

/// <summary>The rows of one source, rebuilt only when its file, its edits or the search text changed (the idle panel allocates nothing).</summary>
internal sealed class TuningView
{
    private int _revision = -1;
    private string _filter = "";

    public TuningView(TuningSource source)
    {
        Source = source;
        FileName = Path.GetFileName(source.Path);
    }

    public TuningSource Source { get; }

    public string FileName { get; }

    public List<TuningGroup> Groups { get; } = [];

    public void Refresh(string filter)
    {
        if (_revision == Source.Revision && _filter == filter)
            return;
        _revision = Source.Revision;
        _filter = filter;
        Rebuild(filter);
    }

    /// <summary>Apart from <see cref="Refresh"/>, whose every call would otherwise allocate the closure of the lambdas.</summary>
    private void Rebuild(string filter)
    {
        Groups.Clear();
        foreach (var group in Source.Entries.Where(entry => entry.Key.Contains(filter, StringComparison.OrdinalIgnoreCase)).GroupBy(entry => GroupOf(entry.Key)))
        {
            var rows = group.Select(entry => Row(entry, group.Key)).ToList();
            Groups.Add(new TuningGroup(group.Key, $"tuning.group.{group.Key}", rows, rows.Count(row => row.Field.Edited)));
        }
    }

    private TuningRow Row(ParamEntry file, string group)
    {
        var entry = Source.Current(file);
        var edited = Source.IsEdited(entry.Key);
        var tooltip = $"{entry.Key}\n文件第 {entry.Line} 行";
        if (edited)
            tooltip += $"\n文件中：{file.Value}{(file.Tuned ? " @tuned" : "")}";
        var name = entry.Key.Length > group.Length + 1 ? entry.Key[(group.Length + 1)..] : entry.Key;
        var field = new UiField(name) { Id = entry.Key, Tooltip = tooltip, Mark = entry.Tuned ? UiMark.Tuned : UiMark.Unmarked, Edited = edited, ResetLabel = "恢复文件里的值" };
        var kind = Parse(entry.Key, entry.Value, out var numbers);
        // The same field cannot show a file value of another shape; then the menu has nothing to restore it to.
        if (Parse(entry.Key, file.Value, out var fileNumbers) != kind)
            fileNumbers = numbers;
        return new TuningRow(entry.Key, $"tuning.key.{entry.Key}", field, kind, entry.Value, file.Value, numbers, fileNumbers, ParamValueFormat.Decimals(file.Value), ParamValueFormat.Speed(file.Value));
    }

    private static TuningKind Parse(string key, string value, out Vector3 numbers)
    {
        numbers = default;
        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is not (1 or 3))
            return TuningKind.Text;
        for (var i = 0; i < parts.Length; i++)
        {
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                return TuningKind.Text;
            numbers[i] = number;
        }
        if (parts.Length == 1)
            return TuningKind.Number;
        return TuningPanel.IsColorKey(key) ? TuningKind.Color : TuningKind.Vector;
    }

    private static string GroupOf(string key)
    {
        var dot = key.IndexOf('.');
        return dot > 0 ? key[..dot] : key;
    }
}
