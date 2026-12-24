using System.Diagnostics.CodeAnalysis;
using ZEngine.Core.Scenes;
using FilePath = System.IO.Path;

namespace ZEngine.Editor;

/// <summary>The world around the region files at one moment: its text and the files it names. Immutable, so an undo step keeps two of them.</summary>
internal sealed record WorldState(WorldFile World, string Text, IReadOnlyList<SceneFile> Regions);

/// <summary>An entity that a change puts into another region's file (<see cref="SceneDocument.Moves"/>).</summary>
public readonly record struct RegionChange(string Entity, string From, string To);

// The .world side of the document: which region files are open, the world's own text, and what keeps the files in line with the regions.
public sealed partial class SceneDocument
{
    private readonly List<IReadOnlyList<SceneFile>> _otherWorlds = [];
    private readonly HashSet<string> _knownWorlds = new(StringComparer.OrdinalIgnoreCase);
    private WorldState? _world;
    private IReadOnlyList<RegionChange> _moves = [];
    private IReadOnlyList<MisplacedEntity>? _misplaced;
    private bool _settles = true;

    /// <summary>The open <c>.world</c> with its unsaved changes; null when a single scene is open.</summary>
    public WorldFile? World => _world?.World;

    /// <summary>The file that was opened: the <c>.world</c>, or the one scene.</summary>
    public string Path => World?.Path ?? Main.Path;

    /// <summary>The region files in the order of the world file; the one scene when there is no world.</summary>
    public IReadOnlyList<SceneFile> Regions => _world?.Regions ?? [Main];

    /// <summary>The regions of <see cref="Composed"/>; null without a world and while a prefab is open.</summary>
    public RegionMap? RegionMap { get; private set; }

    /// <summary>What the running drag moves to another region's file; empty otherwise.</summary>
    public IReadOnlyList<RegionChange> Moves => _gesture == null ? [] : _moves;

    /// <summary>Entities written in another region's file than the one they stand in (edited as text); <see cref="SceneEdit.MoveHome"/> puts them right.</summary>
    public IReadOnlyList<MisplacedEntity> Misplaced => _misplaced ??= RegionMap == null ? [] : [.. RegionMap.Misplaced(Composed)];

    /// <summary>The files <see cref="Composed"/> is made of: all regions, or the prefab that is open.</summary>
    internal IReadOnlyList<SceneFile> Files => _open.Count == 1 ? Regions : [Target];

    internal WorldState? WorldState => _world;

    /// <summary>A new world of one region, written when it is saved: <paramref name="path"/> and the region's file beside it.</summary>
    public static SceneDocument CreateNewWorld(string path, ComponentRegistry registry, params IReadOnlyList<string> assetFolders)
    {
        const string name = "room_1";
        var text = WorldText.Create(name, name + SceneFile.SceneExtension);
        var world = WorldFile.Parse(text, path);
        var region = SceneFile.Create(world.RegionFiles[0], registry);
        SceneEdit.FillRegion(region, SceneNames.EntityPrefix + name, SceneEdit.DefaultRegionCenter, SceneEdit.DefaultRegionSize);
        return Create(region, new WorldState(world, text, [region]), PrefabLibrary.Scan(registry, assetFolders), assetFolders, isNew: true);
    }

    /// <summary>The name of the region written in a file; the file's name when there is none.</summary>
    public string RegionNameOf(SceneFile file) => RegionMap?.Of(file)?.Name ?? FilePath.GetFileNameWithoutExtension(file.Path);

    private static SceneDocument LoadWorld(string path, PrefabLibrary prefabs, IReadOnlyList<string> assetFolders)
    {
        var text = File.ReadAllText(path);
        var world = WorldFile.Parse(text, path);
        var regions = world.RegionFiles.Select(file => SceneFile.Load(file, prefabs.Registry)).ToArray();
        return Create(regions[0], new WorldState(world, text, regions), prefabs, assetFolders, isNew: false);
    }

    /// <summary>Replaces the world inside an edit; files that stay are the same objects.</summary>
    internal void SetWorld(WorldState state)
    {
        _world = state;
        foreach (var region in state.Regions)
            region.Lock = _lock;
        _otherScenes.RemoveAll(other => state.Regions.Any(region => region != other && SamePath(region.Path, other.Path)));
        if (!state.Regions.Contains(Main))
            _open[0] = _open[0] with { File = state.Regions[0] };
        _dirty = null;
    }

    /// <summary>Changes the world's text inside an edit; the region files stay.</summary>
    internal void SetWorldText(string text)
    {
        if (text != _world!.Text)
            SetWorld(_world with { Text = text, World = WorldFile.Parse(text, Path) });
    }

    private RegionMap? MapOf(ComposedScene scene) => _world == null || _open.Count > 1 ? null : RegionMap.FromScene(scene);

    /// <summary>
    /// Puts every entity whose place changed into the file of the region it now stands in, as part of the running edit.
    /// Entities that were already written in another file than their region's, and that the edit does not touch, stay there:
    /// an edit never changes files for a reason the person cannot see.
    /// </summary>
    private void Settle(SceneEdit edit)
    {
        _moves = [];
        if (_world == null || _open.Count > 1)
            return;
        edit.Refresh();
        var scene = edit.Scene;
        var map = RegionMap.FromScene(scene);
        var before = Misplaced.ToDictionary(item => item.Entity.Id, StringComparer.Ordinal);
        var moves = new List<RegionChange>();
        foreach (var (entity, owner) in map.Misplaced(scene).ToArray())
        {
            if (before.TryGetValue(entity.Id, out var old) && old.Owner.Id == owner.Id && old.Entity.World == entity.World)
                continue;
            RegionMove.Move(scene, entity.Id, owner.File);
            // Something that was just made never was in the other file.
            if (Composed.Find(entity.Id) is { } known && known.Source.File != owner.File)
                moves.Add(new RegionChange(entity.Id, RegionNameOf(known.Source.File), owner.Name));
        }
        if (moves.Count > 0)
            _moves = moves;
    }

    /// <summary>Puts entities into the file of what they hang on, for edits that set parents as text.</summary>
    internal void FollowParents()
    {
        for (var found = _world != null; found;)
        {
            found = false;
            foreach (var file in Regions)
            {
                foreach (var entity in file.Entities.Where(entity => entity.Parent != null && file.Find(SceneNames.FileEntityOf(entity.Parent.Text)) == null).ToArray())
                {
                    if (Regions.FirstOrDefault(region => region.Find(SceneNames.FileEntityOf(entity.Parent!.Text)) != null) is not { } target)
                        continue;
                    file.RemoveEntity(entity.Id);
                    target.Insert(entity);
                    found = true;
                }
            }
        }
    }

    /// <summary>The world's text as somebody else left it on disk; <paramref name="Next"/> is null when both sides changed it.</summary>
    private sealed record OutsideWorld(WorldState? Next, IReadOnlyList<SceneFile> Added, string Text, (DateTime Time, long Length) Stamp);

    private OutsideWorld? ReadOutsideWorld()
    {
        if (_world == null || !_stamps.TryGetValue(Path, out var known))
            return null;
        var stamp = Stamp(Path);
        if (stamp == known || stamp == default)
            return null;
        try
        {
            var text = File.ReadAllText(Path);
            if (text == _world.Text || _world.Text != _saved[Path])
                return new OutsideWorld(null, [], text, stamp);
            var added = new List<SceneFile>();
            return new OutsideWorld(ReadState(text, added), added, text, stamp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        catch (FormatException e)
        {
            _stamps[Path] = stamp;
            Say(true, $"{FilePath.GetFileName(Path)} 在外部改坏了，先用打开时的内容：{e.Message}");
            return null;
        }
    }

    private WorldState ReadState(string text, List<SceneFile> added)
    {
        var world = WorldFile.Parse(text, Path);
        var regions = new List<SceneFile>();
        foreach (var path in world.RegionFiles)
        {
            var file = Regions.FirstOrDefault(region => SamePath(region.Path, path));
            if (file == null)
                added.Add(file = SceneFile.Load(path, Registry));
            regions.Add(file);
        }
        return new WorldState(world, text, regions);
    }

    private void TrackWorld()
    {
        _saved[Path] = _world!.Text;
        _stamps[Path] = Stamp(Path);
        _dirty = null;
    }

    // Regions may refer to each other, so those of one world are read and checked together.
    private void LoadOtherWorlds()
    {
        foreach (var path in FilesIn(WorldFile.Extension).Where(path => !SamePath(path, Path) && !_knownWorlds.Contains(path)).ToArray())
        {
            _otherWorlds.Add(ReadOther(() => WorldFile.Load(path).RegionFiles.Select(LoadOther).ToArray()));
            _knownWorlds.Add(path);
        }
    }

    private IEnumerable<string> FilesIn(string extension) => _assetFolders.Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(folder, "*" + extension, SearchOption.AllDirectories));

    private static T ReadOther<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
        {
            throw new EditRefusedException($"这个改动要检查所有场景，但有一个读不了：{e.Message}");
        }
    }

    private SceneFile LoadOther(string path)
    {
        if (TryFindLoaded(path, out var known))
            return known;
        var scene = SceneFile.Load(path, Registry);
        scene.Lock = _lock;
        _otherScenes.Add(scene);
        Track(scene);
        _gesture?.Snapshot.AddLoaded(scene);
        return scene;
    }

    private bool TryFindLoaded(string path, [NotNullWhen(true)] out SceneFile? file) => (file = AllFiles().FirstOrDefault(known => SamePath(known.Path, path))) != null;
}
