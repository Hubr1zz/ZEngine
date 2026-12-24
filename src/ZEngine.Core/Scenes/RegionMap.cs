using System.Numerics;

namespace ZEngine.Core.Scenes;

/// <summary>A region of a composed world: the file it is written in, its bounds and how it loads.</summary>
/// <param name="Id">Id of the entity with the <c>region</c> component.</param>
public sealed record Region(string Id, SceneFile File, Vector3 Min, Vector3 Max, float ViewDistance, bool FarOnly)
{
    /// <summary>The id without <c>entity.</c>.</summary>
    public string Name { get; } = SceneNames.NameOf(Id);

    /// <summary>Lower bounds belong to the region, upper ones do not, so a point between two rooms is in one of them.</summary>
    public bool Contains(Vector3 point) => point.X >= Min.X && point.Y >= Min.Y && point.Z >= Min.Z && point.X < Max.X && point.Y < Max.Y && point.Z < Max.Z;

    public float Volume => (Max.X - Min.X) * (Max.Y - Min.Y) * (Max.Z - Min.Z);
}

/// <summary>An entity whose place is in another region than the file it is written in.</summary>
public readonly record struct MisplacedEntity(ComposedEntity Entity, Region Owner);

/// <summary>
/// Which region a point belongs to. Things belong to the region that holds their origin, wherever the rest of them
/// reaches; children go with the entity they hang on.
/// </summary>
public sealed class RegionMap
{
    private RegionMap(IReadOnlyList<Region> regions)
    {
        Regions = regions;
    }

    /// <summary>In ordinal id order.</summary>
    public IReadOnlyList<Region> Regions { get; }

    /// <summary>The regions of a composed world; throws when a file has none or several, or a region is turned.</summary>
    public static RegionMap FromScene(ComposedScene scene)
    {
        var errors = new List<SceneError>();
        var regions = new List<Region>();
        foreach (var (entity, region) in scene.Each<RegionComponent>())
        {
            var file = entity.Source.File;
            if (entity.IsTurned)
                errors.Add(new SceneError(file.Path, entity.Source.Source.Line, $"{entity.Id}: a region cannot be rotated"));
            if (regions.FirstOrDefault(other => other.File == file) is { } first)
                errors.Add(new SceneError(file.Path, entity.Source.Source.Line, $"{entity.Id} and {first.Id} are both regions; a file holds one"));
            var half = entity.WorldExtent(region.Size) * 0.5f;
            regions.Add(new Region(entity.Id, file, entity.Position - half, entity.Position + half, region.ViewDistance, region.FarOnly));
        }
        foreach (var file in scene.Files.Where(file => regions.All(region => region.File != file)))
            errors.Add(new SceneError(file.Path, 0, "no entity has a 'region'; a file of a world holds one region"));
        if (errors.Count > 0)
            throw new SceneFormatException(errors);
        return new RegionMap(regions);
    }

    /// <summary>The region a point is in, or null outside all. Where regions overlap (a closet inside a hall) the smallest wins, then the first by id.</summary>
    public Region? RegionAt(Vector3 point)
    {
        Region? best = null;
        // Runs every frame: an enumerator of the interface would allocate.
        for (var i = 0; i < Regions.Count; i++)
        {
            var region = Regions[i];
            if (region.Contains(point) && (best == null || region.Volume < best.Volume))
                best = region;
        }
        return best;
    }

    /// <summary>The region something at <paramref name="point"/> is written in: <see cref="RegionAt"/>, and outside all regions the nearest one.</summary>
    public Region OwnerOf(Vector3 point)
    {
        if (RegionAt(point) is { } inside)
            return inside;
        var best = Regions[0];
        var distance = float.MaxValue;
        for (var i = 0; i < Regions.Count; i++)
        {
            var region = Regions[i];
            var candidate = CellId.BoxDistance(point, region.Min, region.Max);
            if (candidate >= distance)
                continue;
            best = region;
            distance = candidate;
        }
        return best;
    }

    /// <summary>Entities without a parent that <see cref="OwnerOf"/> puts in another file: what <see cref="RegionMove"/> should move. Entities without a place (no transform) and the regions themselves are skipped.</summary>
    public IEnumerable<MisplacedEntity> Misplaced(ComposedScene scene)
    {
        foreach (var entity in scene.Entities)
        {
            if (entity.Parent != null || entity.Source.Child.Length > 0 || !entity.Has<TransformComponent>() || entity.Has<RegionComponent>())
                continue;
            var owner = OwnerOf(entity.Position);
            if (owner.File != entity.Source.File)
                yield return new MisplacedEntity(entity, owner);
        }
    }

    /// <summary>Checks that the passages of a world join regions that exist and touch both; returns every problem.</summary>
    public IReadOnlyList<string> CheckPassages(WorldFile world)
    {
        var problems = new List<string>();
        foreach (var passage in world.Passages)
        {
            foreach (var id in (string[])[passage.From, passage.To])
            {
                if (Find(id) is not { } region)
                    problems.Add($"{world.Path}: passage.{passage.Name}: '{id}' is not a region of this world");
                else if (!Touches(passage, region))
                    problems.Add($"{world.Path}: passage.{passage.Name} does not touch {id}");
            }
        }
        return problems;
    }

    /// <summary>The region a file holds, or null for a file outside the world.</summary>
    public Region? Of(SceneFile file) => Regions.FirstOrDefault(region => region.File == file);

    /// <summary>The region of an entity id, or null.</summary>
    public Region? Find(string id)
    {
        for (var i = 0; i < Regions.Count; i++)
        {
            if (Regions[i].Id == id)
                return Regions[i];
        }
        return null;
    }

    /// <summary>Whether a passage lies in or against a region, as <see cref="CheckPassages"/> wants for both of its regions.</summary>
    public static bool IsTouching(in WorldPassage passage, Region region) => Touches(passage, region);

    private static bool Touches(WorldPassage passage, Region region)
    {
        var min = passage.Position - passage.Size * 0.5f;
        var max = passage.Position + passage.Size * 0.5f;
        return max.X >= region.Min.X && max.Y >= region.Min.Y && max.Z >= region.Min.Z && min.X <= region.Max.X && min.Y <= region.Max.Y && min.Z <= region.Max.Z;
    }
}
