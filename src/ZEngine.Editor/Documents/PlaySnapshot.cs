using ZEngine.Core.Scenes;

namespace ZEngine.Editor;

/// <summary>
/// Something a person changed in the scene while the game ran. <paramref name="Key"/> is a field of the entity, or a whole
/// component (<see cref="IsComponent"/>); "" when the whole entity was added (<paramref name="Before"/> null), deleted
/// (<paramref name="After"/> null) or unpacked from its prefab.
/// </summary>
public sealed record PlayChange(SceneFile File, string Entity, string Key, string? Before, string? After)
{
    /// <summary>The component was added or removed; its fields stay or go together.</summary>
    public bool IsComponent { get; init; }
}

/// <summary>
/// The scene as it was when play mode began. While it runs, edits are ordinary commands; at the end each field is kept or
/// taken back (<see cref="Finish"/>), what is kept becoming one command on the edit mode's undo stack. Nothing the
/// simulation does is in here: it never writes to the scene text.
/// </summary>
public sealed class PlaySnapshot
{
    private readonly SceneDocument _document;
    private readonly FileSnapshot _start;

    public PlaySnapshot(SceneDocument document)
    {
        _document = document;
        _start = new FileSnapshot(document.AllFiles());
        document.IsPlaying = true;
        document.History.Floor = document.History.Position;
    }

    /// <summary>What differs from the start now, field by field.</summary>
    public IReadOnlyList<PlayChange> Changes()
    {
        var result = new List<PlayChange>();
        var changes = _start.Changes(_document.AllFiles());
        foreach (var change in changes)
        {
            foreach (var (id, before, after) in change.Entities)
            {
                // Moved to another region's file: one entity that changed, not one that went and one that came.
                if (before == null && FindMoved(changes, change.File, id, wasThere: true) != null)
                    continue;
                Compare(result, change.File, id, before, after ?? FindMoved(changes, change.File, id, wasThere: false));
            }
        }
        return result;
    }

    /// <summary>
    /// Ends play mode: everything goes back to the start except <paramref name="keep"/>. False (with a message) when the kept
    /// changes do not fit together without the others; play mode then goes on as it was.
    /// </summary>
    public bool Finish(IReadOnlyList<PlayChange> keep)
    {
        var history = _document.History;
        var position = history.Position;
        var after = _start.Changes(_document.AllFiles());
        _document.UndoTo(history.Floor);
        var fits = keep.Count == 0 || _document.Edit("保留试玩中的改动", _ =>
        {
            foreach (var change in keep)
            {
                var target = after.Single(file => file.File == change.File).Entities.Single(entity => entity.Id == change.Entity).After ?? FindMoved(after, change.File, change.Entity, wasThere: false);
                var conflict = new MergeConflict(change.File.Path, change.Entity, change.Key, change.Before, change.After);
                change.File.Restore(change.Entity, SceneMerge.Take(change.File.Find(change.Entity), target, conflict));
            }
            _document.FollowParents();
        });
        if (!fits)
        {
            while (history.Position < position && history.Redo())
            {
            }
            return false;
        }
        history.DropRedo();
        history.Floor = 0;
        _document.IsPlaying = false;
        return true;
    }

    // The entity in another region's file than the given one: as it was there before, or as it is there now.
    private SceneEntity? FindMoved(List<FileChange> changes, SceneFile file, string id, bool wasThere)
    {
        if (!_document.Regions.Contains(file))
            return null;
        foreach (var other in changes.Where(other => other.File != file && _document.Regions.Contains(other.File)))
        {
            var found = other.Entities.FirstOrDefault(entity => entity.Id == id);
            if (wasThere && found is { Before: not null, After: null })
                return found.Before;
            if (!wasThere && found is { Before: null, After: not null })
                return found.After;
        }
        return null;
    }

    private void Compare(List<PlayChange> result, SceneFile file, string id, SceneEntity? before, SceneEntity? after)
    {
        if (before == null || after == null)
        {
            result.Add(new PlayChange(file, id, "", before == null ? null : "", after == null ? null : ""));
            return;
        }
        if (before.Prefab == null != (after.Prefab == null))
        {
            result.Add(new PlayChange(file, id, "", "", ""));
            return;
        }
        var components = new HashSet<string>(StringComparer.Ordinal);
        Add(SceneNames.ParentKey, before.Parent, after.Parent);
        Add(SceneNames.PrefabKey, before.Prefab, after.Prefab);
        foreach (var path in before.Values.Keys.Union(after.Values.Keys))
        {
            var (had, has) = (before.Has(path.Component, path.Child), after.Has(path.Component, path.Child));
            if (had != has && !IsFromPrefab(after, path))
            {
                var component = SceneMerge.ComponentKey(path);
                if (components.Add(component))
                    result.Add(new PlayChange(file, id, component, had ? "" : null, has ? "" : null) { IsComponent = true });
                continue;
            }
            Add(path.Key, before.Values.GetValueOrDefault(path), after.Values.GetValueOrDefault(path));
        }
        foreach (var child in before.Removed.Keys.Union(after.Removed.Keys))
            Add($"{SceneNames.RemovedKey}.{child}", before.Removed.GetValueOrDefault(child), after.Removed.GetValueOrDefault(child));

        void Add(string key, SceneValue? old, SceneValue? now)
        {
            if (old?.Text != now?.Text || old?.Tuned != now?.Tuned)
                result.Add(new PlayChange(file, id, key, old?.Text, now?.Text));
        }
    }

    // An instance may list single fields of these; any other component is there with all its fields or not at all.
    private bool IsFromPrefab(SceneEntity entity, FieldPath path) => entity.Prefab != null && _document.Prefabs.Contains(entity.Prefab.Text) && _document.Prefabs.Expand(entity.Prefab.Text).Find(path.Child)?.Has(path.Component) == true;
}
