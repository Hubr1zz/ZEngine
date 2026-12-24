using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using FilePath = System.IO.Path;

namespace ZEngine.Editor;

// What a command may change about a world: its regions, the passages between them, the streaming numbers.
public sealed partial class SceneEdit
{
    /// <summary>Opening of a new passage, as far as the rooms are that large (m).</summary>
    private const float PassageSize = 3f;

    /// <summary>How far a new passage reaches into both regions together (m).</summary>
    private const float PassageDepth = 0.6f;

    /// <summary>Regions that overlap less than this only touch (m).</summary>
    private const float Touching = 0.001f;

    /// <summary>A little below the ground, so that a floor at height 0 is inside.</summary>
    public static Vector3 DefaultRegionCenter { get; } = new(0f, 3.5f, 0f);

    public static Vector3 DefaultRegionSize { get; } = new(16f, 8f, 16f);

    /// <summary>The scene is a world made of regions.</summary>
    public bool IsWorld => _document.World != null;

    /// <summary>Adds a region with a file of its own beside the world file. Returns the id of its entity.</summary>
    public string AddRegion(string name, Vector3 center, Vector3 size)
    {
        var world = OpenWorld();
        if (!SceneNames.IsSegment(name))
            throw new EditRefusedException($"名字“{name}”不行：用小写字母开头，只含小写字母、数字和下划线");
        var id = SceneNames.EntityPrefix + name;
        if (_document.Files.Any(file => file.Find(id) != null))
            throw new EditRefusedException($"已经有叫“{name}”的物体");
        var fileName = name + SceneFile.SceneExtension;
        var path = FilePath.Combine(FilePath.GetDirectoryName(world.World.Path) ?? "", fileName);
        if (System.IO.File.Exists(path))
            throw new EditRefusedException($"文件夹里已经有 {fileName}，换个名字");
        var file = SceneFile.Create(path, _document.Registry);
        FillRegion(file, id, center, size);
        var text = WorldText.AddRegion(world.Text, FreeName(world.Text, "region", name), fileName);
        var next = WorldFile.Parse(text, world.World.Path);
        SceneFile[] files = [.. world.Regions, file];
        _document.SetWorld(new WorldState(next, text, [.. next.RegionFiles.Select(region => files.First(candidate => string.Equals(candidate.Path, region, StringComparison.OrdinalIgnoreCase)))]));
        Touch();
        return id;
    }

    /// <summary>Center of the first place east of <paramref name="region"/> where a region of its size overlaps no other.</summary>
    public static Vector3 FreePlaceBeside(RegionMap map, Region region)
    {
        var size = region.Max - region.Min;
        var min = region.Min with { X = region.Max.X };
        while (map.Regions.FirstOrDefault(other => Overlaps(min, min + size, other)) is { } taken)
            min.X = taken.Max.X;
        return min + size * 0.5f;
    }

    private static bool Overlaps(Vector3 min, Vector3 max, Region region) => Vector3.LessThanAll(min + new Vector3(Touching), region.Max) && Vector3.GreaterThanAll(max - new Vector3(Touching), region.Min);

    /// <summary>Takes a region with everything in it, and its passages, out of the world. Its file stays on disk.</summary>
    public void RemoveRegion(string id)
    {
        var world = OpenWorld();
        if (world.Regions.Count == 1)
            throw new EditRefusedException("世界至少要有一个区域");
        var file = RegionFile(id);
        var gone = Scene.Entities.Where(entity => entity.Source.File == file).Select(entity => entity.Id).ToHashSet(StringComparer.Ordinal);
        var left = world.Regions.Where(region => region != file).ToArray();
        foreach (var region in left)
            PrefabOperations.ClearReferences(region, gone);
        var text = world.World.Passages.Where(passage => passage.From == id || passage.To == id).Aggregate(world.Text, (current, passage) => WorldText.RemovePassage(current, passage.Name));
        text = WorldText.RemoveRegion(text, FilePath.GetRelativePath(FilePath.GetDirectoryName(world.World.Path) ?? "", file.Path).Replace('\\', '/'));
        _document.SetWorld(new WorldState(WorldFile.Parse(text, world.World.Path), text, left));
        Touch();
    }

    /// <summary>Joins two regions by an opening where they meet. Returns the name of the passage.</summary>
    public string AddPassage(string from, string to)
    {
        var world = OpenWorld();
        if (from == to)
            throw new EditRefusedException("通路要连接两个不同的区域");
        var map = RegionMap.FromScene(Scene);
        var a = map.Regions.First(region => region.Id == from);
        var b = map.Regions.First(region => region.Id == to);
        var name = FreeName(world.Text, "passage", $"{a.Name}_{b.Name}");
        var (position, size) = Opening(a, b);
        _document.SetWorldText(WorldText.AddPassage(world.Text, new WorldPassage(name, from, to, position, size)));
        return name;
    }

    /// <summary>Puts a passage back to where its two regions meet now, e.g. after one was moved.</summary>
    public void ResetPassage(string name)
    {
        var world = OpenWorld();
        var passage = world.World.Passages.First(passage => passage.Name == name);
        var map = RegionMap.FromScene(Scene);
        var (position, size) = Opening(map.Regions.First(region => region.Id == passage.From), map.Regions.First(region => region.Id == passage.To));
        SetPassage(name, position, size);
    }

    public void SetPassage(string name, Vector3 position, Vector3 size)
    {
        var text = WorldText.Set(OpenWorld().Text, $"passage.{name}.position", WorldText.Format(position));
        _document.SetWorldText(WorldText.Set(text, $"passage.{name}.size", WorldText.Format(size)));
    }

    /// <summary>Changes a <c>stream.*</c> number of the world.</summary>
    public void SetStream(string key, string value)
    {
        var text = WorldText.Set(OpenWorld().Text, $"stream.{key}", value);
        try
        {
            _document.SetWorldText(text);
        }
        catch (FormatException e)
        {
            throw new EditRefusedException($"这个值不行：{e.Message}");
        }
    }

    public void RemovePassage(string name) => _document.SetWorldText(WorldText.RemovePassage(OpenWorld().Text, name));

    /// <summary>Moves entities that stand in another region than the one they are written in to that region's file (<see cref="SceneDocument.Misplaced"/>).</summary>
    public void MoveHome()
    {
        OpenWorld();
        var scene = Scene;
        foreach (var (entity, owner) in RegionMap.FromScene(scene).Misplaced(scene).ToArray())
            RegionMove.Move(scene, entity.Id, owner.File);
        Touch();
    }

    /// <summary>The region entity of a new region file.</summary>
    internal static void FillRegion(SceneFile file, string id, Vector3 center, Vector3 size)
    {
        file.AddEntity(id);
        file.SetComponent(id, new TransformComponent { Position = center });
        file.AddComponent(id, file.Registry.Get<RegionComponent>().Id);
        file.SetComponent(id, new RegionComponent { Size = size });
    }

    internal void Refresh()
    {
        _composed = null;
        Prefabs.Invalidate();
    }

    private WorldState OpenWorld()
    {
        if (_document.IsPlaying)
            throw new EditRefusedException("试玩中不能改区域和通路，先停止试玩");
        if (_document.Open.Count > 1)
            throw new EditRefusedException("先回到世界，再改区域");
        return _document.WorldState ?? throw new EditRefusedException("打开的是单个场景，没有区域");
    }

    private SceneFile RegionFile(string id)
    {
        var entity = Find(Scene, id);
        if (!entity.Has<RegionComponent>())
            throw new EditRefusedException($"“{entity.Name}”不是区域");
        return entity.Source.File;
    }

    private bool IsRegion(ComposedEntity entity) => _document.WorldState != null && _document.Open.Count == 1 && entity.Has<RegionComponent>();

    private static string FreeName(string text, string kind, string name)
    {
        var entries = ParamDocument.Parse(text).Entries;
        var free = name;
        for (var number = 2; entries.Any(entry => entry.Key.StartsWith($"{kind}.{free}.", StringComparison.Ordinal)); number++)
            free = $"{name}_{number}";
        return free;
    }

    // Across the faces that touch (or the gap between them) it is as thick as it must be to reach both; along them door-sized, standing on the floor.
    private static (Vector3 Position, Vector3 Size) Opening(Region a, Region b)
    {
        var low = Vector3.Max(a.Min, b.Min);
        var high = Vector3.Min(a.Max, b.Max);
        var position = (low + high) * 0.5f;
        var size = Vector3.Zero;
        for (var axis = 0; axis < 3; axis++)
        {
            var shared = high[axis] - low[axis];
            size[axis] = shared <= 0f ? PassageDepth - shared : MathF.Min(shared, PassageSize);
        }
        if (high.Y > low.Y)
            position.Y = low.Y + size.Y * 0.5f;
        return (position, size);
    }
}
