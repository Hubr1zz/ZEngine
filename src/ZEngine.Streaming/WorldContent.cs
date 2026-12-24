using System.Diagnostics;
using System.Globalization;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Streaming;

/// <summary>A region of an opened world with its table of contents.</summary>
public sealed record RegionContent(Region Region, RegionIndex Index);

/// <summary>
/// An opened <c>.world</c>: its text, its regions and where the cells' data is. <see cref="Open"/> derives what the cache does
/// not have; afterwards everything is read on demand, from any thread.
/// </summary>
public sealed class WorldContent
{
    private WorldContent(WorldFile file, ComposedScene scene, RegionMap map, string assetRoot, StreamCache cache, RegionContent[] regions, WorldRain? rain, WorldMoisture? moisture)
    {
        File = file;
        Scene = scene;
        Map = map;
        AssetRoot = assetRoot;
        Cache = cache;
        Regions = regions;
        Rain = rain;
        Moisture = moisture;
        Parts = [.. regions.SelectMany(region => region.Index.Parts)];
        var solid = new SortedDictionary<CellId, PartInfo[]>();
        foreach (var cell in Parts.Where(part => part.ColliderTriangles > 0).GroupBy(part => part.Cell))
            solid.Add(cell.Key, [.. cell]);
        SolidCells = solid;
    }

    internal StreamCache Cache { get; }

    public WorldFile File { get; }

    /// <summary>All region files as one scene.</summary>
    public ComposedScene Scene { get; }

    public RegionMap Map { get; }

    public string AssetRoot { get; }

    /// <summary>In the order of <see cref="RegionMap.Regions"/>.</summary>
    public IReadOnlyList<RegionContent> Regions { get; }

    /// <summary>All parts, by region, then cell.</summary>
    public IReadOnlyList<PartInfo> Parts { get; }

    /// <summary>The rain map; null when it was opened without rain.</summary>
    public WorldRain? Rain { get; }

    /// <summary>The moisture field; null when it was opened without one.</summary>
    public WorldMoisture? Moisture { get; }

    /// <summary>Cells the simulation can ask for, with the parts (one per region) that have solids there.</summary>
    public IReadOnlyDictionary<CellId, PartInfo[]> SolidCells { get; }

    /// <summary>
    /// Opens a composed world. Passages that do not fit the regions throw; entities outside the region they are written in
    /// are only reported, because they still load where they stand.
    /// </summary>
    /// <param name="cacheRoot">Folder of derived data; the world gets a folder of its own in it.</param>
    /// <param name="rain">What its rain map is built with (<see cref="RainScene.ReadSettings"/>); null = no rain in the picture.</param>
    /// <param name="moisture">The world's own moisture values; null = no field.</param>
    public static WorldContent Open(WorldFile file, ComposedScene scene, string assetRoot, string cacheRoot, TextWriter log, RainSettings? rain = null, MoistureSettings? moisture = null)
    {
        var started = Stopwatch.GetTimestamp();
        var map = RegionMap.FromScene(scene);
        var problems = map.CheckPassages(file);
        if (problems.Count > 0)
            throw new FormatException(string.Join('\n', problems));
        foreach (var misplaced in map.Misplaced(scene))
            log.WriteLine($"world: warning: {misplaced.Entity.Id} ({misplaced.Entity.Source.File.Path}) stands in {misplaced.Owner.Id}");
        WorldObjects.Check(scene);
        WarnAbout<MoverComponent>(scene, "movers", log);
        WarnAbout<TerrainComponent>(scene, "terrain (use a box with a collider)", log);
        var name = Path.GetFileNameWithoutExtension(file.Path);
        var cache = new StreamCache(Path.Combine(cacheRoot, $"{name}-{Fnv1a64.Hash(Path.GetFullPath(file.Path).ToUpperInvariant()):x16}"));
        var models = new ModelHashes(assetRoot);
        var cell = file.Stream.Cell;
        var regions = new RegionContent[map.Regions.Count];
        var heights = new RegionHeights[rain == null ? 0 : regions.Length];
        var logs = new StringWriter?[regions.Length];
        string?[] dressings = [.. map.Regions.Select(region => DressingPath(scene.Of(region.File), assetRoot, log))];
        ForEach(regions.Length, i =>
        {
            var region = map.Regions[i];
            var part = scene.Of(region.File);
            var hash = RegionBuilder.Hash(part, cell, models, dressings[i]);
            var path = cache.RegionPath(region.Name, hash);
            var index = cache.TryLoadRegion(path);
            Scene? loaded = null;
            if (index == null)
            {
                logs[i] = new StringWriter(CultureInfo.InvariantCulture);
                loaded = SceneLoader.Load(part, assetRoot, logs[i]!);
                var dressing = dressings[i] is { } source ? DressingFile.Read(System.IO.File.ReadAllText(source), source) : null;
                var (fresh, data) = RegionBuilder.Build(part, loaded, dressing, assetRoot, region.FarOnly, cell, cache, logs[i]!);
                cache.SaveRegion(path, fresh, data);
                index = cache.TryLoadRegion(path) ?? throw new IOException($"derived data of {region.Id} cannot be read back from {path}");
            }
            if (rain != null)
            {
                var heightsPath = cache.HeightsPath(region.Name, hash, RainHeights.Suffix(rain));
                var known = cache.TryLoadHeights(heightsPath);
                if (known == null)
                {
                    logs[i] ??= new StringWriter(CultureInfo.InvariantCulture);
                    cache.SaveHeights(heightsPath, RainHeights.Build(loaded ?? SceneLoader.Load(part, assetRoot, logs[i]!), rain));
                    known = cache.TryLoadHeights(heightsPath) ?? throw new IOException($"derived heights of {region.Id} cannot be read back from {heightsPath}");
                }
                heights[i] = known;
            }
            regions[i] = new RegionContent(region, index with { Parts = [.. index.Parts.Select(info => info with { Region = i })] });
        });
        foreach (var text in logs)
            log.Write(text);
        CheckAtlases(regions);
        var derived = logs.Count(text => text != null);
        if (derived > 0)
            cache.Clean([.. regions.Select(region => region.Index)], heights);
        var content = new WorldContent(file, scene, map, assetRoot, cache, regions, rain == null ? null : new WorldRain(cache, rain, heights), moisture == null ? null : new WorldMoisture(moisture, scene, map));
        log.WriteLine($"world: {file.Path}: {regions.Length} region(s), {content.Parts.Count} part(s) in {content.Parts.Select(part => part.Cell).Distinct().Count()} cell(s) of {cell} m, {content.SolidCells.Count} with solids; {derived} region(s) derived, {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
        if (content.Parts.Any(part => part.Dressing.Any))
            log.WriteLine($"dressing: {content.Parts.Sum(part => part.Dressing.Flats + part.Dressing.Cards + part.Dressing.Hangs)} card(s) and {content.Parts.Sum(part => part.Dressing.Decals)} decal(s) in {regions.Count(region => region.Index.Dressing != null)} region(s)");
        return content;
    }

    private static string? DressingPath(ComposedScene region, string assetRoot, TextWriter log)
    {
        if (region.Single<DressingComponent>() is not { } dressing)
            return null;
        var path = Path.GetFullPath(Path.Combine(assetRoot, dressing.Component.Source));
        if (System.IO.File.Exists(path))
            return path;
        log.WriteLine($"world: warning: {dressing.Entity.Id}: dressing '{dressing.Component.Source}' not found");
        return null;
    }

    // The renderer binds one atlas of each kind.
    private static void CheckAtlases(RegionContent[] regions)
    {
        RegionContent[] dressed = [.. regions.Where(region => region.Index.Dressing != null)];
        foreach (var region in dressed)
        {
            var (first, other) = (dressed[0].Index.Dressing!, region.Index.Dressing!);
            if (first.FoliageAtlas != other.FoliageAtlas || first.DecalAtlas != other.DecalAtlas)
                throw new FormatException($"the regions of a world share one foliage and one decal atlas: {dressed[0].Region.File.Path} has {first.FoliageAtlas} and {first.DecalAtlas}, {region.Region.File.Path} has {other.FoliageAtlas} and {other.DecalAtlas}");
        }
    }

    // Regions do not depend on each other; the pool's thread count leaves the machine usable. The first failure comes out as it is.
    private static void ForEach(int count, Action<int> action) => WorkerPool.Shared.Run(new EachJob(action), count, 1);

    private readonly struct EachJob(Action<int> action) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            for (var i = start; i < end; i++)
                action(i);
        }
    }

    // What the renderer computes from a whole scene at once has no streamed form yet; it must not vanish without a word.
    private static void WarnAbout<T>(ComposedScene scene, string what, TextWriter log)
        where T : struct
    {
        var count = scene.Each<T>().Count();
        if (count > 0)
            log.WriteLine($"world: warning: {count} entities with {what}: not shown in a streamed world yet");
    }

    /// <param name="withDressing">Also reads its cards and decals (<see cref="PartData.Dressing"/>).</param>
    public PartData LoadPart(PartInfo part, bool withDressing = false) => Cache.LoadPart(Regions[part.Region].Index, part, withDressing);

    public Mesh LoadMesh(string key) => Cache.LoadMesh(key);

    public TextureImage LoadTexture(string key) => Cache.LoadTexture(key);
}
