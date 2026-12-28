using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Streaming;

/// <summary>What the indirect light of a region is worth.</summary>
public enum ProbeState
{
    /// <summary>Never baked: it has light.ambient only.</summary>
    Missing,

    /// <summary>The region or one near it changed since; the picture shows the old light until the new one is there.</summary>
    Old,
    Baking,
    Ready,

    /// <summary>The bake failed; the log says why.</summary>
    Failed,
}

/// <summary>
/// The probes of a streamed world (D22 "流式世界的探针"). All regions share one grid that lies on multiples of probe.spacing
/// from the world origin. A region is baked together with the whole regions nearer than <see cref="Reach"/>, and openings of
/// those into regions farther away are closed, or the sky would shine in through them. The result is cached under a hash of
/// everything it was made from, so an edit bakes only the regions around it again. <see cref="Fill"/> runs on loading
/// threads, everything else on the render thread.
/// </summary>
public sealed class WorldProbes
{
    /// <summary>Regions nearer than this are part of a bake, and light that bounces is followed this far out of the region (m).</summary>
    public const float Reach = 16f;

    /// <summary>Change when the same region should give other probes; the version of the single scene's bake counts too.</summary>
    private const int Version = 2;

    /// <summary>Bakes start only after the picture has been this one for a while: an editor makes a new one with every edit.</summary>
    private static readonly TimeSpan _quiet = TimeSpan.FromSeconds(0.8);

    /// <summary>One bake at a time on a thread of its own; the work itself runs on <see cref="WorkerPool"/>.</summary>
    private sealed class BakeJob(WorldProbes probes) : LoadJob
    {
        public int Region { get; set; } = -1;

        public CancellationTokenSource? Cancel { get; set; }

        public RegionTiles? Result { get; private set; }

        public string Message { get; private set; } = "";

        protected override void Load()
        {
            Result = null;
            try
            {
                (Result, Message) = probes.Bake(Region, Cancel!.Token);
            }
            catch (OperationCanceledException)
            {
                Message = "";
            }
#pragma warning disable CA1031 // The picture goes on without this region's light; the message is logged.
            catch (Exception e) when (e is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                Message = $"probes: {probes._content.Regions[Region].Region.Id}: {e.Message}";
            }
        }
    }

    private readonly WorldContent _content;
    private readonly RenderSettings _settings;
    private readonly Palette _palette;
    private readonly Material[] _materials;
    private readonly int[] _firstMaterial;
    private readonly Light[] _sun;
    private readonly LoadQueue _bakes;
    private readonly TextWriter _log;
    private readonly int _levels;
    private readonly byte[]?[] _lightHashes;
    private readonly string[] _paths;
    private readonly ProbeState[] _states;
    private readonly RegionTiles?[] _regions;
    private readonly Queue<RegionTiles> _changed = new();
    private readonly BakeJob _job;
    private long _since;
    private bool _isChecked;

    /// <param name="materials">Of all regions.</param>
    /// <param name="firstMaterial">Where those of each region begin.</param>
    /// <param name="palette">The open palette, for the rows of <see cref="Light.BounceRow"/>.</param>
    /// <param name="settings">The probe.* values; not changed any more.</param>
    /// <param name="bakes">Runs the bakes in the background, one after the other; its owner outlives this.</param>
    public WorldProbes(WorldContent content, IEnumerable<Material> materials, int[] firstMaterial, Palette palette, RenderSettings settings, LoadQueue bakes, TextWriter log)
    {
        _content = content;
        _settings = settings;
        _palette = palette;
        _materials = [.. materials, new Material("probes.closed", 0, 0f, Vector3.Zero, false) { DoubleSided = true }];
        _firstMaterial = firstMaterial;
        _sun = content.Suns();
        _bakes = bakes;
        _log = log;
        _levels = ProbeBricks.LevelsFor(settings.ProbeSpacing, settings.ProbeMaxSpacing);
        _lightHashes = new byte[content.Regions.Count][];
        _paths = new string[content.Regions.Count];
        _states = new ProbeState[content.Regions.Count];
        _regions = new RegionTiles[content.Regions.Count];
        _job = new BakeJob(this);
        Window = new ProbeWindow(settings.ProbeSpacing, settings.ProbeSunApart && ShadowSetup.FindMainLight(_sun, _sun.Length) >= 0);
    }

    public ProbeWindow Window { get; }

    public IReadOnlyList<Region> Regions => _content.Map.Regions;

    /// <summary>By the index of <see cref="Regions"/>.</summary>
    public IReadOnlyList<ProbeState> States => _states;

    /// <summary>
    /// Once per frame: takes a finished bake and starts the next one, the nearest region first. The first call finds out what
    /// the cache has.
    /// </summary>
    /// <param name="wait">Bakes, here and now, every region that the window reaches into.</param>
    public void Update(Vector3 camera, bool wait)
    {
        if (!_isChecked)
            CheckCache();
        if (wait)
        {
            while (FindNearest(camera, true) is var region and >= 0)
                BakeNow(region);
            return;
        }
        if (!_job.IsDone)
            return;
        if (_job.Region >= 0)
            Take();
        if (Stopwatch.GetElapsedTime(_since) < _quiet || FindNearest(camera, false) is not (var next and >= 0))
            return;
        _job.Region = next;
        _job.Cancel = new CancellationTokenSource();
        _states[next] = ProbeState.Baking;
        _bakes.Run(_job);
    }

    /// <summary>Bakes what the cache does not have for the whole world, before it is shown or without showing it.</summary>
    public void BakeAll()
    {
        CheckCache();
        for (var i = 0; i < _states.Length; i++)
        {
            if (_states[i] != ProbeState.Ready)
                BakeNow(i);
        }
        CleanCache();
    }

    /// <summary>Stops a bake that runs in the background; the next <see cref="Update"/> starts again.</summary>
    public void Stop()
    {
        _job.Cancel?.Cancel();
        _since = Stopwatch.GetTimestamp();
    }

    /// <summary>A region that has other probes than before, once for each time.</summary>
    internal bool TryTakeChanged(out RegionTiles region) => _changed.TryDequeue(out region!);

    /// <summary>Fills a tile of the window with what the regions have now.</summary>
    internal void Fill((int X, int Y, int Z) tile, ProbeBlocks.Buffers buffers)
    {
        buffers.Clear();
        for (var i = 0; i < _regions.Length; i++)
        {
            if (Volatile.Read(ref _regions[i]) is not { } region || !region.Blocks.TryGetValue(tile, out var block))
                continue;
            using var stream = StreamCache.OpenTile(region, block);
            ProbeBlocks.AddTo(buffers, stream);
        }
    }

    private void CheckCache()
    {
        _isChecked = true;
        _since = Stopwatch.GetTimestamp();
        WorkerPool.Shared.Run(new CheckJob(this), _states.Length, 1);
        foreach (var region in _regions)
        {
            if (region != null)
                _changed.Enqueue(region);
        }
        var ready = _states.Count(state => state == ProbeState.Ready);
        if (ready < _states.Length)
            _log.WriteLine($"probes: {ready} of {_states.Length} region(s) are baked, the rest follows");
        else
            CleanCache();
    }

    private readonly struct CheckJob(WorldProbes probes) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            for (var i = start; i < end; i++)
                probes.Check(i);
        }
    }

    private void Check(int region)
    {
        var name = _content.Regions[region].Region.Name;
        _paths[region] = _content.Cache.ProbesPath(name, Key(region));
        var found = StreamCache.TryLoadProbes(_paths[region], Window.Spacing, Window.HasTwoStates);
        _states[region] = found == null ? ProbeState.Missing : ProbeState.Ready;
        if (found == null && _content.Cache.TryLoadNewestProbes(name, Window.Spacing, Window.HasTwoStates) is { } old)
        {
            _states[region] = ProbeState.Old;
            found = old;
        }
        Volatile.Write(ref _regions[region], found);
    }

    // -1 = none to bake. A failed region is left alone until the world is opened again.
    private int FindNearest(Vector3 camera, bool inWindow)
    {
        var best = -1;
        var distance = float.MaxValue;
        for (var i = 0; i < _states.Length; i++)
        {
            if (_states[i] is not (ProbeState.Missing or ProbeState.Old) || (inWindow && !IsInWindow(i)))
                continue;
            var region = _content.Regions[i].Region;
            var candidate = CellId.BoxDistance(camera, region.Min, region.Max);
            if (candidate >= distance)
                continue;
            best = i;
            distance = candidate;
        }
        return best;
    }

    private bool IsInWindow(int region)
    {
        var bounds = _content.Regions[region].Region;
        var padding = new Vector3(ProbeBaker.GridPadding + Window.Spacing * ProbeBricks.BrickCells);
        var min = new Vector3(Window.First.X, Window.First.Y, Window.First.Z) * Window.TileSize - padding;
        var max = min + new Vector3(BoxWindow.Side, BoxWindow.Levels, BoxWindow.Side) * Window.TileSize + 2f * padding;
        return bounds.Max.X >= min.X && bounds.Max.Y >= min.Y && bounds.Max.Z >= min.Z && bounds.Min.X <= max.X && bounds.Min.Y <= max.Y && bounds.Min.Z <= max.Z;
    }

    private void BakeNow(int region)
    {
        // Not caught: a picture made without the light would only look finished.
        var (probes, message) = Bake(region, default);
        Set(region, probes, message);
    }

    private void Take()
    {
        var region = _job.Region;
        _job.Region = -1;
        _job.Cancel!.Dispose();
        _job.Cancel = null;
        if (_job.Result != null)
            Set(region, _job.Result, _job.Message);
        else if (_job.Message.Length == 0)
            _states[region] = _regions[region] == null ? ProbeState.Missing : ProbeState.Old;
        else
        {
            _states[region] = ProbeState.Failed;
            _log.WriteLine(_job.Message);
        }
        if (_states.All(state => state == ProbeState.Ready))
            CleanCache();
    }

    private void Set(int region, RegionTiles probes, string message)
    {
        var old = _regions[region];
        Volatile.Write(ref _regions[region], probes);
        _states[region] = ProbeState.Ready;
        if (old != null)
            _changed.Enqueue(old);
        _changed.Enqueue(probes);
        _log.WriteLine(message);
    }

    private void CleanCache() => _content.Cache.CleanProbes(_paths);

    /// <summary>The regions that are baked together with <paramref name="region"/>, itself included, in world order.</summary>
    internal int[] Members(int region)
    {
        var bounds = _content.Regions[region].Region;
        return [.. Enumerable.Range(0, _content.Regions.Count).Where(i => i == region || Distance(bounds, _content.Regions[i].Region) < Reach)];
    }

    private static float Distance(Region a, Region b)
    {
        var gap = Vector3.Max(Vector3.Max(a.Min - b.Max, b.Min - a.Max), Vector3.Zero);
        return gap.Length();
    }

    /// <summary>The passages that lead out of <paramref name="members"/>.</summary>
    private IEnumerable<WorldPassage> Closed(int[] members)
    {
        var ids = members.Select(i => _content.Regions[i].Region.Id).ToHashSet(StringComparer.Ordinal);
        return _content.File.Passages.Where(passage => ids.Contains(passage.From) != ids.Contains(passage.To));
    }

    /// <summary>Hash of everything the probes of a region are made from.</summary>
    internal string Key(int region)
    {
        var members = Members(region);
        var bounds = _content.Regions[region].Region;
        var lights = new List<Light>(_sun);
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{Version} {ProbeBlocks.Version} {bounds.Min} {bounds.Max}\n");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var member in members)
        {
            var other = _content.Regions[member].Region;
            var lit = LitBox(member);
            text.Append(CultureInfo.InvariantCulture, $"region {other.Id} {other.Min} {other.Max} lit {lit.Min} {lit.Max}\n");
            hash.AppendData(LightHash(member));
        }
        foreach (var passage in Closed(members))
            text.Append(CultureInfo.InvariantCulture, $"closed {passage.Position} {passage.Size}\n");
        text.Append(ProbeCache.BakeKey(_settings, lights, _palette));
        text.Append(ProbeCache.LightKey(lights));
        hash.AppendData(Encoding.UTF8.GetBytes(text.ToString()));
        return Convert.ToHexStringLower(hash.GetHashAndReset().AsSpan(0, 16));
    }

    /// <summary>Hash of what a region adds to the light: its meshes where they stand, how their materials reflect and glow, and its lights.</summary>
    private byte[] LightHash(int region)
    {
        // Two threads may both make it; it comes out the same.
        if (Volatile.Read(ref _lightHashes[region]) is { } known)
            return known;
        var text = new StringBuilder();
        var lights = new List<Light>();
        AppendSurfaces(text, region, lights);
        text.Append(ProbeCache.LightKey(lights));
        foreach (var light in lights.Where(light => !light.IsGlow))
            text.Append(CultureInfo.InvariantCulture, $"bounce_row {light.BounceRow} {_palette.FindRow(light.BounceRow)?.Index ?? -1}\n");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
        Volatile.Write(ref _lightHashes[region], hash);
        return hash;
    }

    /// <summary>The meshes of a region where they stand and how their materials reflect and glow, as text; collects its lights.</summary>
    internal void AppendSurfaces(StringBuilder text, int region, List<Light> lights)
    {
        for (var i = _firstMaterial[region]; i < _firstMaterial[region] + _content.Regions[region].Index.Materials.Count; i++)
        {
            var material = _materials[i];
            text.Append(CultureInfo.InvariantCulture, $"material {material.AverageColor} {material.Emissive} {material.EmissiveKind} {material.EmissiveColor} {material.CastsShadows} {material.DoubleSided} {material.Foliage}\n");
        }
        foreach (var part in PartsOf(region))
        {
            foreach (var instance in part.Instances)
                text.Append(CultureInfo.InvariantCulture, $"mesh {instance.Mesh} {instance.Material} {FieldText.Format(instance.World)}\n");
            lights.AddRange(part.Lights);
        }
    }

    private IEnumerable<PartData> PartsOf(int region) => _content.Parts.Where(part => part.Region == region && part.IsDrawn).Select(part => _content.LoadPart(part));

    private (RegionTiles Probes, string Message) Bake(int region, CancellationToken cancel)
    {
        var started = Stopwatch.GetTimestamp();
        var owner = _content.Regions[region].Region;
        var members = Members(region);
        var (volume, first, last) = Bake(region, members, Reach, cancel);
        var isStored = new bool[volume.Count];
        foreach (var probe in last)
            isStored[probe] = true;
        var isOwned = new bool[volume.Count];
        var (from, to) = GridOf(region);
        WorkerPool.Shared.Run(new OwnJob(_content.Map, owner, volume, first, from, to, isOwned), volume.Count, 4096);
        var blocks = ProbeBlocks.Build(volume, first, isStored, isOwned);
        cancel.ThrowIfCancellationRequested();
        _content.Cache.SaveProbes(_paths[region], Window.Spacing, Window.HasTwoStates, blocks);
        var probes = StreamCache.TryLoadProbes(_paths[region], Window.Spacing, Window.HasTwoStates) ?? throw new IOException($"baked probes cannot be read back from {_paths[region]}");
        return (probes, FormattableString.Invariant($"probes: {owner.Id}: {isOwned.Count(owned => owned)} probe(s), {last.Length} baked for them in {Stopwatch.GetElapsedTime(started).TotalSeconds:F2} s with {members.Length - 1} region(s) around it"));
    }

    /// <summary>Marks the probes of a region: those in its part of the grid that no other region is nearer to.</summary>
    private readonly struct OwnJob(RegionMap map, Region owner, ProbeVolume volume, (int X, int Y, int Z) first, (int X, int Y, int Z) from, (int X, int Y, int Z) to, bool[] isOwned) : IRangeJob
    {
        public void Execute(int start, int end, int worker)
        {
            for (var i = start; i < end; i++)
            {
                var (x, y, z) = (first.X + i % volume.DimX, first.Y + i / volume.DimX % volume.DimY, first.Z + i / (volume.DimX * volume.DimY));
                if (x >= from.X && y >= from.Y && z >= from.Z && x <= to.X && y <= to.Y && z <= to.Z)
                    isOwned[i] = ReferenceEquals(map.OwnerOf(new Vector3(x, y, z) * volume.Spacing), owner);
            }
        }
    }

    private (Vector3 Min, Vector3 Max) LitBox(int region) => _content.LitBox(region);

    /// <summary>First and last probe of the bricks the lit part of a region lies in.</summary>
    private ((int X, int Y, int Z) From, (int X, int Y, int Z) To) GridOf(int region)
    {
        var (min, max) = LitBox(region);
        var (first, end) = ProbeBricks.Cover(min, max, Window.Spacing);
        const int cells = ProbeBricks.BrickCells;
        return ((first.X * cells, first.Y * cells, first.Z * cells), (end.X * cells, end.Y * cells, end.Z * cells));
    }

    /// <summary>
    /// Bakes the probes around <paramref name="region"/> in the light of <paramref name="members"/>.
    /// </summary>
    /// <param name="reach">How far around the region bounced light is known; farther out it is taken from the edge.</param>
    /// <returns>The grid, the world coordinates of its first probe, and the probes with final values: those of the region's own part of the grid and one brick around it, which smoothing and interpolation reach into.</returns>
    internal (ProbeVolume Volume, (int X, int Y, int Z) First, int[] Last) Bake(int region, int[] members, float reach, CancellationToken cancel)
    {
        const int cells = ProbeBricks.BrickCells;
        var owner = _content.Regions[region].Region;
        var scene = Gather(members, cancel);
        var bvh = TriangleBvh.FromScene(scene);
        cancel.ThrowIfCancellationRequested();
        var (from, to) = GridOf(region);
        (int X, int Y, int Z) ringFirst = (from.X / cells - 1, from.Y / cells - 1, from.Z / cells - 1);
        (int X, int Y, int Z) ringEnd = (to.X / cells + 1, to.Y / cells + 1, to.Z / cells + 1);
        // No light is reflected where no member is.
        var min = members.Select(i => LitBox(i).Min).Aggregate(Vector3.Min);
        var max = members.Select(i => LitBox(i).Max).Aggregate(Vector3.Max);
        var own = LitBox(region);
        var (first, end) = ProbeBricks.Cover(Vector3.Max(min, own.Min - new Vector3(reach)), Vector3.Min(max, own.Max + new Vector3(reach)), Window.Spacing);
        first = (Math.Min(first.X, ringFirst.X), Math.Min(first.Y, ringFirst.Y), Math.Min(first.Z, ringFirst.Z));
        end = (Math.Max(end.X, ringEnd.X), Math.Max(end.Y, ringEnd.Y), Math.Max(end.Z, ringEnd.Z));
        var volume = ProbeBricks.TryCreateGrid(first, end, Window.Spacing, _levels, bvh) ?? ProbeBricks.TryCreateGrid(first = ringFirst, ringEnd, Window.Spacing, _levels, bvh);
        if (volume == null)
            throw new InvalidOperationException($"the region is too large for one bake (more than {ProbeBricks.MaxExpandedCount} probes at probe.spacing {Window.Spacing}); split it or raise probe.spacing");
        (int X, int Y, int Z) origin = (first.X * cells, first.Y * cells, first.Z * cells);
        var last = Array.FindAll(volume.Bricks!.Baked, probe =>
        {
            var (x, y, z) = (origin.X + probe % volume.DimX, origin.Y + probe / volume.DimX % volume.DimY, origin.Z + probe / (volume.DimX * volume.DimY));
            return x >= ringFirst.X * cells && y >= ringFirst.Y * cells && z >= ringFirst.Z * cells && x <= ringEnd.X * cells && y <= ringEnd.Y * cells && z <= ringEnd.Z * cells;
        });
        ProbeBaker.Bake(scene, _settings, bvh, volume, cancel, last, scene.Lights.Count);
        return (volume, origin, last);
    }

    /// <summary>What the light of a bake depends on, as a scene: the meshes and lights of <paramref name="members"/>, the sun, and a black box in every passage that leads out of them.</summary>
    private Scene Gather(int[] members, CancellationToken cancel)
    {
        var lights = new List<Light>(_sun);
        var scene = GatherMeshes(members, lights, cancel);
        scene.Lights.AddRange(lights);
        foreach (var passage in Closed(members))
        {
            scene.Meshes.Add(BuiltinScenes.Box(passage.Name, passage.Position - passage.Size * 0.5f, passage.Position + passage.Size * 0.5f));
            scene.Instances.Add(new MeshInstance(scene.Meshes.Count - 1, Matrix4x4.Identity, Vector4.One, _materials.Length - 1));
        }
        return scene;
    }

    /// <summary>The meshes of <paramref name="members"/> with their materials, as a scene without lights; collects their lights.</summary>
    internal Scene GatherMeshes(int[] members, List<Light> lights, CancellationToken cancel)
    {
        var scene = new Scene("probes") { PaletteOpen = _palette };
        scene.Materials.AddRange(_materials);
        var meshes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            foreach (var part in PartsOf(member))
            {
                cancel.ThrowIfCancellationRequested();
                lights.AddRange(part.Lights);
                foreach (var instance in part.Instances)
                {
                    if (!meshes.TryGetValue(instance.Mesh, out var mesh))
                    {
                        meshes.Add(instance.Mesh, mesh = scene.Meshes.Count);
                        scene.Meshes.Add(_content.LoadMesh(instance.Mesh));
                    }
                    scene.Instances.Add(new MeshInstance(mesh, instance.World, instance.BaseColor, _firstMaterial[member] + instance.Material));
                }
            }
        }
        return scene;
    }
}
