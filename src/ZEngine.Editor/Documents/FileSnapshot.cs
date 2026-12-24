using ZEngine.Core.Scenes;

namespace ZEngine.Editor;

/// <summary>What a command changed in one file. Entities are copies: putting one back inserts another copy, so later edits never reach them.</summary>
internal sealed class FileChange(SceneFile file, bool existedBefore, bool existsAfter, IReadOnlyList<(string Id, SceneEntity? Before, SceneEntity? After)> entities)
{
    public SceneFile File { get; } = file;

    public bool ExistedBefore { get; } = existedBefore;

    public bool ExistsAfter { get; } = existsAfter;

    public IReadOnlyList<(string Id, SceneEntity? Before, SceneEntity? After)> Entities { get; } = entities;
}

/// <summary>Every open file as it was when an edit began, to find out what the edit changed and to take it back.</summary>
internal sealed class FileSnapshot
{
    private readonly Dictionary<SceneFile, Dictionary<string, SceneEntity>> _files = [];
    private bool _hasLoaded;

    public FileSnapshot(IEnumerable<SceneFile> files)
    {
        foreach (var file in files)
            _files.Add(file, file.Entities.ToDictionary(entity => entity.Id, entity => entity.CloneAs(entity.Id), StringComparer.Ordinal));
    }

    /// <summary>Files read from disk while the edit ran are part of the start, not of the change.</summary>
    public void AddLoaded(SceneFile file)
    {
        _hasLoaded = true;
        _files.TryAdd(file, file.Entities.ToDictionary(entity => entity.Id, entity => entity.CloneAs(entity.Id), StringComparer.Ordinal));
    }

    /// <summary>
    /// True when a file of <paramref name="files"/> that is none of <paramref name="regions"/> may differ from the start:
    /// it changed, came or went, or files were read during the edit (those were never checked against the others).
    /// </summary>
    public bool ChangedOutside(IReadOnlyList<SceneFile> regions, IReadOnlyCollection<SceneFile> files)
    {
        if (_hasLoaded || files.Any(file => !_files.ContainsKey(file)))
            return true;
        var present = files.ToHashSet();
        foreach (var (file, before) in _files)
        {
            if (!present.Contains(file))
                return true;
            if (regions.Contains(file))
                continue;
            if (file.Entities.Count != before.Count)
                return true;
            foreach (var entity in file.Entities)
            {
                if (!before.TryGetValue(entity.Id, out var old) || !old.SameAs(entity))
                    return true;
            }
        }
        return false;
    }

    /// <summary>The differences between the start and <paramref name="files"/>.</summary>
    public List<FileChange> Changes(IReadOnlyCollection<SceneFile> files)
    {
        var changes = new List<FileChange>();
        foreach (var (file, before) in _files)
        {
            var isGone = !files.Contains(file);
            var entities = new List<(string, SceneEntity?, SceneEntity?)>();
            foreach (var entity in file.Entities)
            {
                if (!before.TryGetValue(entity.Id, out var old))
                    entities.Add((entity.Id, null, entity.CloneAs(entity.Id)));
                else if (!old.SameAs(entity))
                    entities.Add((entity.Id, old, entity.CloneAs(entity.Id)));
            }
            foreach (var (id, old) in before)
            {
                if (file.Find(id) == null)
                    entities.Add((id, old, null));
            }
            if (entities.Count > 0 || isGone)
                changes.Add(new FileChange(file, true, !isGone, entities));
        }
        foreach (var file in files.Where(file => !_files.ContainsKey(file)))
            changes.Add(new FileChange(file, false, true, []));
        return changes;
    }
}
