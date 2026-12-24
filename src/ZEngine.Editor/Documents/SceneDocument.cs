using System.Diagnostics.CodeAnalysis;
using System.Text;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using FilePath = System.IO.Path;

namespace ZEngine.Editor;

/// <summary>One step of the breadcrumbs: the scene, then the prefabs opened from it.</summary>
public sealed record OpenFile(SceneFile File, IReadOnlyList<string> Selected);

/// <summary>Something the person should read: a refused edit, a merged change from outside.</summary>
public readonly record struct DocumentMessage(bool IsProblem, string Text);

/// <summary>
/// The scene being edited: one <c>.scene</c> file or all regions of a <c>.world</c>, every prefab, and the undo stack (docs/编辑器.md). All changes go through
/// <see cref="Edit"/> or <see cref="Begin"/>; the files are locked otherwise, for extensions too. Nothing here draws or
/// needs a window. After every change <see cref="Composed"/> is new and <see cref="Version"/> differs.
/// </summary>
/// <remarks>
/// With a world open the region files are composed together, and an entity that a change puts across a border moves to the
/// other region's file inside the same command.
/// </remarks>
public sealed partial class SceneDocument
{
    private static int _versions;

    private readonly SceneEditLock _lock = new();
    private readonly IReadOnlyList<string> _assetFolders;
    private readonly List<OpenFile> _open = [];
    private readonly List<SceneFile> _otherScenes = [];
    private readonly Dictionary<string, string> _saved = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime Time, long Length)> _stamps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<SceneFile, string> _texts = [];
    private readonly Queue<DocumentMessage> _messages = [];
    private List<string>? _dirty;
    private SceneGesture? _gesture;

    private SceneDocument(SceneFile scene, WorldState? world, PrefabLibrary prefabs, IReadOnlyList<string> assetFolders)
    {
        _open.Add(new OpenFile(scene, []));
        _world = world;
        Prefabs = prefabs;
        _assetFolders = assetFolders;
        foreach (var region in Regions)
            region.Lock = _lock;
        Prefabs.Lock = _lock;
        Composed = ComposedScene.Compose(Regions, Prefabs);
        RegionMap = MapOf(Composed);
    }

    /// <summary>The scene file; of a world one of its regions, where new things are written until their place decides.</summary>
    public SceneFile Main => _open[0].File;

    public PrefabLibrary Prefabs { get; }

    public ComponentRegistry Registry => Prefabs.Registry;

    /// <summary>What is being edited: <see cref="Main"/>, or the prefab opened last.</summary>
    public SceneFile Target => _open[^1].File;

    /// <summary>From the scene or world to <see cref="Target"/>.</summary>
    public IReadOnlyList<OpenFile> Open => _open;

    /// <summary><see cref="Target"/> with prefabs merged in; of a world all regions together.</summary>
    public ComposedScene Composed { get; private set; }

    /// <summary>Changes whenever <see cref="Composed"/> does; another document never has the same.</summary>
    public int Version { get; private set; } = NextVersion();

    public CommandStack History { get; } = new();

    public Selection Selection { get; } = new();

    /// <summary>True while a drag previews its change.</summary>
    public bool IsInGesture => _gesture != null;

    /// <summary>Commands, undo and opening other files are refused while this is set (the reason, in Chinese).</summary>
    public string? ReadOnlyReason { get; set; }

    /// <summary>The game runs: files are not created, renamed, opened, saved or read again until it stops.</summary>
    public bool IsPlaying { get; internal set; }

    /// <summary>Opens a scene or world file; throws <see cref="FormatException"/> when it or a prefab it uses cannot be read.</summary>
    /// <param name="assetFolders">Folders with the project's prefabs and scenes.</param>
    public static SceneDocument Load(string path, ComponentRegistry registry, params IReadOnlyList<string> assetFolders)
    {
        var prefabs = PrefabLibrary.Scan(registry, assetFolders);
        if (WorldFile.IsWorld(path))
            return LoadWorld(path, prefabs, assetFolders);
        return Create(SceneFile.Load(path, registry), null, prefabs, assetFolders, isNew: false);
    }

    /// <summary>A new scene that is written to <paramref name="path"/> when it is saved.</summary>
    public static SceneDocument CreateNew(string path, ComponentRegistry registry, params IReadOnlyList<string> assetFolders) => Create(SceneFile.Create(path, registry), null, PrefabLibrary.Scan(registry, assetFolders), assetFolders, isNew: true);

    private static SceneDocument Create(SceneFile scene, WorldState? world, PrefabLibrary prefabs, IReadOnlyList<string> assetFolders, bool isNew)
    {
        var document = new SceneDocument(scene, world, prefabs, assetFolders);
        foreach (var id in prefabs.Ids.ToArray())
            document.ReadPrefab(id);
        if (isNew)
            return document;
        foreach (var region in document.Regions)
            document.Track(region);
        if (world != null)
            document.TrackWorld();
        foreach (var missing in document.Regions.SelectMany(region => region.MissingFields))
            document.Say(false, missing.Message);
        return document;
    }

    // ---- Edits ----

    /// <summary>
    /// Runs one undoable change. <paramref name="name"/> is what the 编辑 menu shows. When the change is refused or the scene
    /// would no longer hold together, nothing is changed, a message says why (<see cref="TryTakeMessage"/>) and the result is false.
    /// </summary>
    public bool Edit(string name, Action<SceneEdit> change) => Edit(name, change, settles: true);

    // Without settles entities stay in the file they are in, also across a region's border: text from outside stays as it was written.
    private bool Edit(string name, Action<SceneEdit> change, bool settles)
    {
        if (!CanChange())
            return false;
        _settles = settles;
        try
        {
            using var gesture = Begin(name);
            return gesture.Apply(change) && gesture.Commit();
        }
        finally
        {
            _settles = true;
        }
    }

    /// <summary>
    /// Starts a change that follows the mouse: every <see cref="SceneGesture.Apply"/> replaces the one before, and
    /// <see cref="SceneGesture.Commit"/> makes the last one a single undo step.
    /// </summary>
    public SceneGesture Begin(string name)
    {
        if (_gesture != null)
            throw new InvalidOperationException("another drag is running");
        return _gesture = new SceneGesture(this, name, new FileSnapshot(AllFiles()), [.. Selection.Ids]);
    }

    public bool Undo() => CanChange() && History.Undo();

    public bool Redo() => CanChange() && History.Redo();

    /// <summary>Takes back commands until <paramref name="position"/> of them are left (end of play mode).</summary>
    public void UndoTo(int position)
    {
        while (History.Position > position && History.Undo())
        {
        }
    }

    // ---- Files ----

    /// <summary>Opens a prefab by itself; <see cref="Open"/> leads back.</summary>
    public bool OpenPrefab(string prefabId)
    {
        if (IsPlaying || !CanChange() || !Prefabs.Contains(prefabId))
            return false;
        var file = Prefabs.Get(prefabId);
        if (_open.FindIndex(open => open.File == file) is var index and >= 0)
            return Return(index);
        _open[^1] = _open[^1] with { Selected = [.. Selection.Ids] };
        _open.Add(new OpenFile(file, []));
        Selection.Clear();
        Recompose();
        return true;
    }

    /// <summary>Back to a step of the breadcrumbs.</summary>
    public bool Return(int index)
    {
        if (!CanChange() || index < 0 || index >= _open.Count - 1)
            return false;
        _open.RemoveRange(index + 1, _open.Count - index - 1);
        Recompose();
        Selection.Set([.. _open[^1].Selected]);
        Selection.Keep(id => Composed.Find(id) != null);
        return true;
    }

    /// <summary>True when <see cref="Save"/> would change a file.</summary>
    public bool IsDirty => DirtyFiles.Count > 0;

    /// <summary>Files that differ from what is on disk, new and deleted ones included.</summary>
    public IReadOnlyList<string> DirtyFiles => _dirty ??= FindDirty();

    /// <summary>
    /// Writes every changed file, the world's own last, and deletes the files of renamed prefabs; the file of a region taken out of the world stays. Returns the written paths.
    /// All new texts are written beside their files first, so a write that fails leaves the disk as it was (<see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>).
    /// Only then the files are replaced one by one; when that stops halfway it throws <see cref="PartialSaveException"/>, and the rest stays unsaved.
    /// </summary>
    public IReadOnlyList<string> Save()
    {
        if (IsPlaying)
            throw new InvalidOperationException("the game is running");
        var dirty = DirtyFiles;
        var files = AllFiles().ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var staged = new List<string>();
        try
        {
            foreach (var path in dirty)
            {
                if (files.TryGetValue(path, out var file))
                    Stage(path, TextOf(file), staged);
                else if (path == World?.Path)
                    Stage(path, _world!.Text, staged);
            }
        }
        catch
        {
            Discard(staged);
            throw;
        }
        var written = new List<string>();
        try
        {
            foreach (var path in dirty)
            {
                if (files.TryGetValue(path, out var file))
                {
                    SafeFile.Move(Temporary(path), path, true);
                    Track(file);
                }
                else if (path == World?.Path)
                {
                    SafeFile.Move(Temporary(path), path, true);
                    TrackWorld();
                }
                else
                {
                    File.Delete(path);
                    _saved.Remove(path);
                    _stamps.Remove(path);
                }
                written.Add(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Discard(staged);
            _dirty = null;
            if (written.Count == 0)
                throw;
            throw new PartialSaveException(written, e);
        }
        _dirty = null;
        return dirty;
    }

    /// <summary>
    /// Looks for files changed by somebody else since they were read or saved. Their changes become a command of their own
    /// (so they can be undone); where they collide with unsaved edits, the edits stay and the conflicts are returned.
    /// </summary>
    public IReadOnlyList<MergeConflict> PollDisk()
    {
        if (_gesture != null || ReadOnlyReason != null || IsPlaying)
            return [];
        // New prefabs first: the files changed with them may already use them.
        foreach (var path in FilesIn(SceneFile.PrefabExtension))
            AddFromDisk(path);
        var world = ReadOutsideWorld();
        var outside = new List<OutsideChange>();
        foreach (var file in AllFiles())
        {
            if (_stamps.TryGetValue(file.Path, out var known) && Stamp(file.Path) is var stamp && stamp != known && stamp != default && ReadOutside(file, stamp) is { } change)
                outside.Add(change);
        }
        return outside.Count == 0 && world == null ? [] : MergeFromDisk(outside, world);
    }

    /// <summary>Takes the other side's values for conflicts of <see cref="PollDisk"/>, as one command.</summary>
    public bool TakeTheirs(IReadOnlyList<MergeConflict> conflicts)
    {
        var added = new List<SceneFile>();
        if (!Edit("采用外部改动", _ => TakeTheirs(conflicts, added), settles: false))
            return false;
        foreach (var file in added)
            Track(file);
        return true;
    }

    private void TakeTheirs(IReadOnlyList<MergeConflict> conflicts, List<SceneFile> added)
    {
        if (World != null && conflicts.Any(conflict => conflict.File == Path))
            SetWorld(ReadState(_saved[Path], added));
        foreach (var file in AllFiles())
        {
            if (!_saved.TryGetValue(file.Path, out var text))
                continue;
            var theirs = SceneFile.Parse(text, file.Path, Registry);
            foreach (var conflict in conflicts.Where(conflict => conflict.File == file.Path))
            {
                if (conflict.IsWholeFile)
                {
                    foreach (var id in file.Entities.Concat(theirs.Entities).Select(entity => entity.Id).Distinct(StringComparer.Ordinal).ToArray())
                        PutBack(file, id, theirs.Find(id)?.CloneAs(id));
                }
                else
                    PutBack(file, conflict.Entity, SceneMerge.Take(file.Find(conflict.Entity), theirs.Find(conflict.Entity), conflict));
            }
        }
        FollowParents();
    }

    // An unsaved drag may have moved it to another region's file; it can only be in one.
    private void PutBack(SceneFile file, string id, SceneEntity? entity)
    {
        file.Restore(id, entity);
        if (entity == null || _world == null || !Regions.Contains(file))
            return;
        foreach (var other in Regions)
        {
            if (other != file && other.Find(id) != null)
                other.RemoveEntity(id);
        }
    }

    public bool TryTakeMessage(out DocumentMessage message) => _messages.TryDequeue(out message);

    // ---- For SceneEdit and SceneGesture ----

    /// <summary>The scene or the regions, the prefabs and the other scenes read so far.</summary>
    internal IReadOnlyCollection<SceneFile> AllFiles() => [.. Regions, .. _otherScenes, .. Prefabs.LoadedFiles];

    /// <summary>Also reads every other scene of the project, for changes that reach all uses of a prefab.</summary>
    internal IReadOnlyCollection<SceneFile> LoadAllFiles()
    {
        LoadOtherWorlds();
        foreach (var path in FilesIn(SceneFile.SceneExtension).ToArray())
            ReadOther(() => LoadOther(path));
        return AllFiles();
    }

    /// <summary>A renamed prefab is another file: what is open stays open.</summary>
    internal void Retarget(SceneFile old, SceneFile renamed)
    {
        for (var i = 0; i < _open.Count; i++)
        {
            if (_open[i].File == old)
                _open[i] = _open[i] with { File = renamed };
        }
    }

    /// <summary>Runs <paramref name="change"/> with the files unlocked and checks the result; false (and a message) when it does not hold.</summary>
    /// <param name="composed">What <see cref="Recompose"/> would make of the files as the change left them, when the check made just that; null otherwise.</param>
    internal bool TryChange(Action<SceneEdit> change, out ComposedScene? composed)
    {
        composed = null;
        _lock.IsOpen = true;
        try
        {
            var edit = new SceneEdit(this, Composed);
            change(edit);
            if (_settles)
                Settle(edit);
            Prefabs.Invalidate();
            composed = Check();
            return true;
        }
        catch (EditRefusedException e)
        {
            Say(true, e.Message);
        }
        catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            Say(true, $"没有生效：{e.Message}");
        }
        finally
        {
            _lock.IsOpen = false;
        }
        return false;
    }

    internal void Restore(IReadOnlyList<FileChange> changes, bool forward)
    {
        _lock.IsOpen = true;
        try
        {
            foreach (var change in changes)
            {
                foreach (var (id, before, after) in change.Entities)
                    change.File.Restore(id, (forward ? after : before)?.CloneAs(id));
            }
            // Region files come and go with the world's text (SetWorld).
            var prefabs = changes.Where(change => change.ExistedBefore != change.ExistsAfter && change.File.IsPrefab).ToArray();
            foreach (var change in prefabs.Where(change => change.ExistsAfter != forward))
                Prefabs.Remove(change.File.PrefabId);
            foreach (var change in prefabs.Where(change => change.ExistsAfter == forward))
                Prefabs.Add(change.File);
            Prefabs.Invalidate();
        }
        finally
        {
            _lock.IsOpen = false;
        }
    }

    internal void EndGesture() => _gesture = null;

    /// <param name="composed">The files composed as they are now, when the caller has that already (<see cref="TryChange"/>).</param>
    internal void Recompose(ComposedScene? composed = null)
    {
        Composed = composed ?? ComposedScene.Compose(Files, Prefabs);
        RegionMap = MapOf(Composed);
        _misplaced = null;
        Selection.Keep(id => Composed.Find(id) != null);
        Version = NextVersion();
    }

    private static int NextVersion() => Interlocked.Increment(ref _versions);

    /// <summary>The texts of these files are no longer current.</summary>
    internal void Forget(IReadOnlyList<FileChange> changes)
    {
        foreach (var change in changes)
            _texts.Remove(change.File);
        _dirty = null;
    }

    /// <summary>The steps opened when a command ran; undoing it goes back there so the person sees what changes.</summary>
    internal void Reopen(IReadOnlyList<SceneFile> files)
    {
        if (files.SequenceEqual(_open.Select(open => open.File)))
            return;
        _open.Clear();
        _open.AddRange(files.Select(file => new OpenFile(file, [])));
    }

    internal void Say(bool isProblem, string text) => _messages.Enqueue(new DocumentMessage(isProblem, text));

    private bool CanChange()
    {
        if (_gesture != null)
            return false;
        if (ReadOnlyReason == null)
            return true;
        Say(true, ReadOnlyReason);
        return false;
    }

    /// <summary>
    /// Everything open must still compose: a change of a prefab can break the scene around it. The other scenes and worlds
    /// read so far are made of their own files and the prefabs, so they are composed again only when a file outside the
    /// regions changed. Returns the regions composed when that is what is shown (no prefab is open), else null.
    /// </summary>
    private ComposedScene? Check()
    {
        var root = ComposedScene.Compose(Regions, Prefabs);
        if (_world != null)
            RegionMap.FromScene(root);
        var shown = _open.Count == 1 ? root : null;
        if (!OthersMayHaveChanged())
            return shown;
        foreach (var world in _otherWorlds)
            ComposedScene.Compose(world, Prefabs);
        var checkedFiles = _otherWorlds.SelectMany(world => world).ToHashSet();
        foreach (var file in _open.Skip(1).Select(open => open.File).Concat(_otherScenes.Where(scene => !checkedFiles.Contains(scene))).Distinct())
            ComposedScene.Compose([file], Prefabs);
        return shown;
    }

    private bool OthersMayHaveChanged()
    {
        if (_open.Count == 1 && _otherWorlds.Count == 0 && _otherScenes.Count == 0)
            return false;
        // Another world can share a region file with the open one.
        if (_gesture == null || _otherWorlds.Any(world => world.Any(Regions.Contains)))
            return true;
        return _gesture.Snapshot.ChangedOutside(Regions, AllFiles());
    }

    private void ReadPrefab(string id)
    {
        try
        {
            Track(Prefabs.Get(id));
        }
        catch (FormatException e)
        {
            Say(true, $"预制体读不了，先不能用：{e.Message}");
        }
    }

    private void AddFromDisk(string path)
    {
        var id = SceneFile.PrefabIdOf(path);
        // Deleted here (by a rename) and not saved yet, or known: nothing new.
        if (Prefabs.Contains(id) || _saved.ContainsKey(path) || !SceneNames.IsPrefabId(id))
            return;
        try
        {
            var file = SceneFile.Load(path, Registry);
            _lock.IsOpen = true;
            Prefabs.Add(file);
            Track(file);
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
        {
            // Half written, broken, or still held by whoever writes it: the next poll tries again.
        }
        finally
        {
            _lock.IsOpen = false;
        }
    }

    /// <summary>A file as the last version both sides had and as it is on disk now.</summary>
    private sealed record OutsideChange(SceneFile File, SceneFile Based, SceneFile Theirs, (DateTime Time, long Length) Stamp);

    private OutsideChange? ReadOutside(SceneFile file, (DateTime Time, long Length) stamp)
    {
        try
        {
            return new OutsideChange(file, SceneFile.Parse(_saved[file.Path], file.Path, Registry), SceneFile.Load(file.Path, Registry), stamp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        catch (FormatException e)
        {
            _stamps[file.Path] = stamp;
            Say(true, $"{FilePath.GetFileName(file.Path)} 在外部改坏了，先用打开时的内容：{e.Message}");
            return null;
        }
    }

    // All files in one command: a scene and the prefab part it names belong together.
    private List<MergeConflict> MergeFromDisk(List<OutsideChange> outside, OutsideWorld? world)
    {
        var conflicts = new List<MergeConflict>();
        var merged = outside.SelectMany(change => SceneMerge.Merge(change.File, change.Based, change.Theirs, conflicts).Select(entity => (change.File, entity.Id, entity.Entity))).ToArray();
        var paths = outside.Select(change => change.File.Path).ToList();
        if (world?.Next != null)
            paths.Add(Path);
        var names = string.Join("、", paths.Select(FilePath.GetFileName));
        var hasChanges = merged.Length > 0 || world?.Next != null;
        var fits = !hasChanges || Edit($"外部改动 {names}", _ =>
        {
            if (world?.Next != null)
                SetWorld(world.Next);
            foreach (var (file, id, entity) in merged)
                file.Restore(id, entity);
        }, settles: false);
        if (world != null)
            TakeWorld(world, fits, conflicts);
        foreach (var (file, based, theirs, stamp) in outside)
        {
            if (fits)
                TakeComments(file, based, theirs);
            _stamps[file.Path] = stamp;
            _saved[file.Path] = theirs.ToText();
        }
        _dirty = null;
        if (!fits)
            return [.. paths.Select(path => new MergeConflict(path, "", "", "", ""))];
        if (hasChanges)
            Say(false, $"已载入 {names} 的外部改动（{merged.Length} 个物体），可以撤销");
        return conflicts;
    }

    private void TakeWorld(OutsideWorld world, bool fits, List<MergeConflict> conflicts)
    {
        if (world.Next == null && world.Text != _world!.Text)
            conflicts.Add(new MergeConflict(Path, "", "", "", ""));
        _stamps[Path] = world.Stamp;
        _saved[Path] = world.Text;
        if (!fits)
            return;
        foreach (var added in world.Added)
            Track(added);
    }

    // The comments at the top and the end belong to no entity, so they are not part of a command.
    private void TakeComments(SceneFile file, SceneFile based, SceneFile theirs)
    {
        _lock.IsOpen = true;
        if (file.Header == based.Header)
            file.Header = theirs.Header;
        if (file.Footer == based.Footer)
            file.Footer = theirs.Footer;
        _lock.IsOpen = false;
        _texts.Remove(file);
    }

    private List<string> FindDirty()
    {
        var files = AllFiles();
        var dirty = files.Where(file => !_saved.TryGetValue(file.Path, out var saved) || saved != TextOf(file)).Select(file => file.Path).ToList();
        dirty.AddRange(_saved.Keys.Where(path => path.EndsWith(SceneFile.PrefabExtension, StringComparison.OrdinalIgnoreCase) && !files.Any(file => SamePath(file.Path, path))));
        // Last, so that a world on disk never names a region file that is not there yet.
        if (_world != null && _saved.GetValueOrDefault(Path) != _world.Text)
            dirty.Add(Path);
        return dirty;
    }

    private string TextOf(SceneFile file)
    {
        if (!_texts.TryGetValue(file, out var text))
            _texts.Add(file, text = file.ToText());
        return text;
    }

    private void Track(SceneFile file)
    {
        _saved[file.Path] = TextOf(file);
        _stamps[file.Path] = Stamp(file.Path);
        _dirty = null;
    }

    private static string Temporary(string path) => path + ".tmp";

    // Listed before it is written: a write that stops halfway leaves a file to remove too.
    private static void Stage(string path, string text, List<string> staged)
    {
        if (FilePath.GetDirectoryName(path) is { Length: > 0 } folder)
            Directory.CreateDirectory(folder);
        staged.Add(Temporary(path));
        File.WriteAllText(Temporary(path), text, new UTF8Encoding(false));
    }

    // Best effort: the save has already failed, and what is reported is why.
    private static void Discard(List<string> staged)
    {
        foreach (var temporary in staged)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static (DateTime Time, long Length) Stamp(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length) : default;
    }

    [SuppressMessage("Globalization", "CA1309", Justification = "Windows paths")]
    private static bool SamePath(string left, string right) => string.Equals(FilePath.GetFullPath(left), FilePath.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
}
