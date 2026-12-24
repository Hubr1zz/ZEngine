namespace ZEngine.Core.Scenes;

/// <summary>Reads the lines of a <see cref="SceneFile"/> and collects every problem instead of stopping at the first.</summary>
internal sealed class SceneFileReader(SceneFile file, string text)
{
    private readonly List<SceneError> _errors = [];
    private readonly List<string> _pending = [];
    private string? _currentEntity;

    public List<SceneError> Read()
    {
        var lineNumber = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            lineNumber++;
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
                ReadBlank();
            else if (trimmed[0] == '#')
                _pending.Add(trimmed);
            else if (!ParamFile.TryParseLine(rawLine, lineNumber, out var line, out var error))
                _errors.Add(new SceneError(file.Path, lineNumber, error[(error.IndexOf(": ", StringComparison.Ordinal) + 2)..]));
            else
                ReadValue(line, new SceneValue(line.Value, line.Tuned, rawLine[line.TailStart..].Trim()) { Line = lineNumber });
        }
        var rest = TakePending();
        if (_currentEntity == null && file.Header.Length == 0)
            file.Header = rest;
        else
            file.Footer = rest;
        return _errors;
    }

    /// <summary>Before the first entity, a blank line ends the file's own comment.</summary>
    private void ReadBlank()
    {
        if (_currentEntity != null || _pending.Count == 0)
            return;
        var block = TakePending();
        file.Header = file.Header.Length == 0 ? block : file.Header + "\n\n" + block;
    }

    private void ReadValue(ParamLine line, SceneValue value)
    {
        var lead = TakePending();
        if (!TrySplitKey(line.Key, out var entityId, out var rest))
        {
            Report(value, $"'{line.Key}': expected entity.<name>.parent, .prefab, .<component>.<field>, .override.<child>.<component>.<field> or .removed.<child>");
            return;
        }
        var isNew = file.Find(entityId) == null;
        var entity = file.GetOrAdd(entityId);
        if (isNew)
            entity.Comment = lead;
        else
            value = value with { Lead = lead };
        _currentEntity = entityId;
        switch (rest)
        {
            case SceneNames.ParentKey:
                if (entity.Parent != null)
                    ReportDuplicate(line.Key, value);
                entity.Parent = value;
                return;
            case SceneNames.PrefabKey:
                if (entity.Prefab != null)
                    ReportDuplicate(line.Key, value);
                if (!SceneNames.IsPrefabId(value.Text))
                    Report(value, $"'{value.Text}' is not a prefab id (prefab.name)");
                entity.Prefab = value;
                return;
        }
        if (rest.StartsWith(SceneNames.RemovedKey + ".", StringComparison.Ordinal))
        {
            if (value.Text != "1")
                Report(value, $"'{line.Key}': expected 1; to bring the part back, delete the line");
            if (!entity.MutableRemoved.TryAdd(rest[(SceneNames.RemovedKey.Length + 1)..], value))
                ReportDuplicate(line.Key, value);
            return;
        }
        if (!TryParseField(rest, out var path))
        {
            Report(value, $"'{line.Key}': expected entity.<name>.<component>.<field>, or .override.<child>.<component>.<field> or .removed.<child> for a child of a prefab instance");
            return;
        }
        if (file.Registry.Find(path.Component) is not { } type)
            Report(value, $"unknown component '{path.Component}'");
        else if (type.Find(path.Field) is not { } field)
            Report(value, $"component '{path.Component}' has no field '{path.Field}' (it has {string.Join(", ", type.Fields.Select(f => f.Name))})");
        else if (!field.IsValid(value.Text, out var error))
            Report(value, $"{path.Component}.{path.Field}: {error}");
        else if (!entity.MutableValues.TryAdd(path, value))
            ReportDuplicate(line.Key, value);
    }

    private static bool TrySplitKey(string key, out string entityId, out string rest)
    {
        entityId = "";
        rest = "";
        if (!key.StartsWith(SceneNames.EntityPrefix, StringComparison.Ordinal))
            return false;
        var dot = key.IndexOf('.', SceneNames.EntityPrefix.Length);
        if (dot < 0)
            return false;
        entityId = key[..dot];
        rest = key[(dot + 1)..];
        return SceneNames.IsFileEntityId(entityId) && SceneNames.IsPath(rest);
    }

    private static bool TryParseField(string rest, out FieldPath path)
    {
        path = default;
        var segments = rest.Split('.');
        if (segments.Length == 2)
        {
            path = new FieldPath("", segments[0], segments[1]);
            return true;
        }
        if (segments.Length < 4 || segments[0] != SceneNames.OverrideKey)
            return false;
        path = new FieldPath(string.Join('.', segments[1..^2]), segments[^2], segments[^1]);
        return true;
    }

    private string TakePending()
    {
        var block = string.Join('\n', _pending);
        _pending.Clear();
        return block;
    }

    private void Report(SceneValue value, string message) => _errors.Add(new SceneError(file.Path, value.Line, message));

    private void ReportDuplicate(string key, SceneValue value) => Report(value, $"duplicate key '{key}'");
}
