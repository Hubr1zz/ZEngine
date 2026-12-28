using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;

namespace ZEngine.Streaming;

/// <summary>Numbers of one frame for the 流式格子 view and for tests.</summary>
/// <param name="Wanted">Parts within view distance of the camera.</param>
/// <param name="Shown">Those that are on the GPU and drawn.</param>
/// <param name="Resources">Parts, meshes, textures and materials that exist, lingering ones included.</param>
/// <param name="References">References to them.</param>
/// <param name="Cards">Dressing cards of the shown parts, without those the moisture took away.</param>
/// <param name="Decals">Dressing decals that are drawn.</param>
public readonly record struct PresentationStats(int Wanted, int Shown, int Resources, int References, long UploadedBytes, long GpuBytes, bool OverBudget, int Cards, int Decals);

/// <summary>
/// The picture of a streamed world: shows the parts within view distance of the camera, their lights and their dressing
/// (<see cref="WorldDressing"/>). Pure presentation,
/// so it follows the camera, not the simulation, and nothing waits for it: loader threads read and decode, the render
/// thread uploads at most <see cref="UploadPerFrame"/> bytes a frame, a part appears once all its meshes are there, and
/// its materials are plain until their textures are. Parts, meshes, textures and materials are shared and reference
/// counted (<see cref="ResourceTable{TKey, TValue}"/>); a part that leaves stays <see cref="LingerFrames"/> frames longer.
/// The rain map, the moisture field and the probes follow the camera on their own (<see cref="WindowTiles{TTile}"/>), because what keeps the rain off may be out of view.
/// </summary>
public sealed class WorldPresentation : IStreamedScene
{
    /// <summary>Uploads of one frame stop after this many bytes (one resource may be larger and then goes alone).</summary>
    public const long UploadPerFrame = 8L << 20;

    /// <summary>
    /// Graphics memory streamed resources should stay under on the 6 GB cards of D15, which leaves 2 GB for render targets,
    /// the fixed part of scenes, the desktop and other programs. Going over only warns.
    /// </summary>
    public const long GpuBudget = 4L << 30;

    public const int LingerFrames = 120;

    /// <summary>A part leaves this many meters beyond the distance it came at.</summary>
    private const float KeepMargin = 4f;

    private const float ReselectDistance = 0.5f;

    private sealed class PartView : IDisposable
    {
        public required PartInfo Info { get; init; }
        public required Task<(PartData Data, DressedPart? Dressing)> Loading { get; init; }
        public PartData? Data;
        public DressedPart? Dressing;
        public ResourceHandle[] Meshes = [];
        public ResourceHandle[] Materials = [];
        public int[] MaterialIndices = [];
        public StreamedBatch? Batch;
        public StreamedCards? Cards;
        public Action<PartView> Freed { get; init; } = _ => { };

        public void Dispose() => Freed(this);
    }

    private sealed class MaterialView : IDisposable
    {
        public required int Index { get; init; }

        /// <summary>Base color, normal, occlusion; invalid = the material has none.</summary>
        public required ResourceHandle[] Textures { get; init; }
        public required StreamedMaterial Gpu { get; set; }
        public int TexturesSet;
        public Action<MaterialView> Freed { get; init; } = _ => { };

        public void Dispose() => Freed(this);
    }

    private readonly WorldContent _content;
    private readonly LoadQueue _queue;
    private readonly TextWriter _log;
    private readonly bool _waitForAll;
    private readonly int[] _firstMaterial;
    private readonly ResourceTable<int, PartView> _parts;
    private readonly ResourceTable<int, MaterialView> _materials;
    private readonly ResourceTable<string, StreamedMesh> _meshes = new(mesh => mesh.Dispose(), 0);
    private readonly ResourceTable<string, StreamedTexture> _textures = new(texture => texture.Dispose(), 0);
    private readonly SortedDictionary<int, ResourceHandle> _wanted = [];
    private readonly List<PartView> _unfinished = [];
    private readonly List<(ResourceHandle Handle, Task<Mesh> Task)> _meshLoads = [];
    private readonly List<(ResourceHandle Handle, Task<TextureImage> Task)> _textureLoads = [];
    private readonly List<MaterialView> _plain = [];
    private Light[] _globalLights;
    private readonly WorldDressing? _dressing;
    private readonly RainTiles? _rain;
    private readonly MoistureTiles? _moisture;
    private readonly ProbeTiles? _probes;
    private readonly WorldVoxels? _voxels;
    private readonly VoxelTiles? _voxelTiles;

    /// <summary>Of the parts that are shown.</summary>
    private readonly List<Light> _partLights = [];
    private readonly List<(float Distance, Light Light)> _lights = [];

    /// <summary>The shown parts that have decals.</summary>
    private readonly List<DressedPart> _decalParts = [];
    private Vector3 _selectedAt = new(float.NaN);
    private StreamedGeometry? _target;
    private long _frame;
    private bool _changed;
    private int _shown;
    private int _cards;
    private bool _tooManyLights;

    /// <param name="allowGaps">Materials a .materials file does not name keep their defaults (editor) instead of throwing.</param>
    /// <param name="waitForAll">Every frame shows everything it should (headless pictures); otherwise only the first one does, and without the light of regions that are not baked yet.</param>
    /// <param name="probes">Runs the bakes of the indirect light and has the probe.* values; null = none in the picture.</param>
    public WorldPresentation(WorldContent content, Palette palette, LoadQueue queue, bool waitForAll, TextWriter log, bool allowGaps = false, (LoadQueue Bakes, RenderSettings Settings)? probes = null)
    {
        _content = content;
        _queue = queue;
        _log = log;
        _waitForAll = waitForAll;
        _parts = new(part => part.Dispose(), LingerFrames);
        _materials = new(material => material.Dispose(), 0);
        var path = content.File.Path;
        Scene = new Scene(Path.GetFileNameWithoutExtension(path)) { SourcePath = Path.GetFullPath(path), Source = content.Scene, AssetRoot = content.AssetRoot };
        _firstMaterial = new int[content.Regions.Count];
        for (var i = 0; i < _firstMaterial.Length; i++)
        {
            _firstMaterial[i] = Scene.Materials.Count;
            Scene.Materials.AddRange(Materials(content.Regions[i], content.AssetRoot, palette, allowGaps));
        }
        _dressing = WorldDressing.Create(content, Scene, palette, log);
        // The sun belongs to the whole world, whichever region file it is written in.
        _globalLights = content.Suns();
        if (_globalLights is [var only] && only == Scene.DefaultLight)
            log.WriteLine($"world '{Scene.Name}' has no lights: added default directional light (-0.4,-1,-0.3), intensity 3");
        Scene.Lights.AddRange(_globalLights);
        // In the order of a scene loaded whole: the cameras of the models, then those of the camera components.
        foreach (var region in content.Regions)
            Scene.Cameras.AddRange(region.Index.ModelCameras);
        SceneLoader.AddCameras(Scene, content.Scene);
        Bounds = (content.Map.Regions.Select(region => region.Min).Aggregate(Vector3.Min), content.Map.Regions.Select(region => region.Max).Aggregate(Vector3.Max));
        Scene.Streamed = this;
        if (content.Rain != null)
            _rain = new RainTiles(content.Rain, queue);
        Scene.RainWindow = _rain?.Window;
        if (content.Moisture != null)
            _moisture = new MoistureTiles(content.Moisture, new MoistureWindow(content.Moisture.Settings), queue);
        Scene.MoistureWindow = _moisture?.Window;
        var lit = content.LitBounds();
        if (_moisture != null)
            _moisture.Window.Content = lit;
        if (probes is { } light)
            _probes = new ProbeTiles(new WorldProbes(content, Scene.Materials, _firstMaterial, palette, light.Settings, light.Bakes, log), queue, waitForAll);
        Scene.ProbeWindow = _probes?.Probes.Window;
        if (_probes != null)
            _probes.Probes.Window.Content = lit;
        Lights = new WorldLights(content, log);
        if (probes is { Settings.ProbeRealtime: not false } realtime)
        {
            _voxels = new WorldVoxels(content, _probes!.Probes, realtime.Settings, realtime.Bakes, log);
            _voxelTiles = new VoxelTiles(_voxels, queue);
            Scene.GiWindow = _voxels.Window;
            _voxels.Window.Content = lit;
        }
        Objects = new WorldObjects(content, Scene, region => Scene.Materials.GetRange(_firstMaterial[region], content.Regions[region].Index.Materials.Count), Scene.GiWindow, probes?.Settings, log);
        if (_voxels != null)
            _voxels.Window.IsWanted = probes?.Settings.ProbeRealtime == true || HasChanging(content, _voxels.Window, log);
    }

    /// <summary>
    /// probe.realtime is not written: the world has something whose light the bake cannot hold, a light shaft, a thing that
    /// moves and shades, or a lamp that its text says the game changes (light.changes). A lamp that the game changes without
    /// that is only known once it does (<see cref="Update"/>).
    /// </summary>
    private static bool HasChanging(WorldContent content, GiWindow window, TextWriter log)
    {
        var shafts = SceneLoader.ReadLights(content.Scene).Count(light => light.HasBeam);
        var lamps = Marked(content.Scene);
        foreach (var (entity, light) in content.Scene.Each<LightComponent>())
        {
            if (light.Changes && light.Type == LightType.Directional)
                log.WriteLine($"gi: warning: {entity.Name}: light.changes does nothing on a directional light, the sun follows the weather and the hour (平行光写 light.changes 不起作用)");
        }
        if (shafts == 0 && lamps == 0 && window.Objects.Count == 0)
        {
            log.WriteLine("gi: real-time probes off until a lamp changes (probe.realtime is not written, and the world has no light shaft, no lamp with light.changes and nothing that moves; 没有会变的光，实时间接光先不开)");
            return false;
        }
        log.WriteLine($"gi: real-time probes on (probe.realtime is not written; the world has {shafts} light shaft(s), {lamps} lamp(s) with light.changes and {window.Objects.Count} thing(s) that move and shade; 有会变的光，实时间接光自动打开)");
        return true;
    }

    /// <summary>How many point and spot lights the text says the game changes (light.changes).</summary>
    private static int Marked(ComposedScene scene) => scene.Each<LightComponent>().Count(pair => pair.Component.Changes && pair.Component.Type != LightType.Directional);

    /// <summary>What the renderer is made for: the materials, cameras and directional lights of the whole world, and this as its moving part.</summary>
    public Scene Scene { get; }

    public (Vector3 Min, Vector3 Max) Bounds { get; }

    public PresentationStats Stats { get; private set; }

    /// <summary>The indirect light; null = opened without.</summary>
    public WorldProbes? Probes => _probes?.Probes;

    /// <summary>The indirect light near the camera follows lamps that are not as baked (not with probe.realtime = 0, or without probes).</summary>
    public bool FollowsLights => _voxels != null;

    /// <summary>The lamps that are not as the scene text says.</summary>
    public WorldLights Lights { get; }

    /// <summary>The things that the game moves.</summary>
    public WorldObjects Objects { get; }

    /// <summary>
    /// The scene text was edited while the world is shown (hot reload): its lights shine as it says now. The cells are not cut
    /// again and nothing is baked again (<see cref="WorldLights.Rewrite"/>); the indirect light follows near the camera unless
    /// probe.realtime = 0 (<see cref="FollowsLights"/>).
    /// </summary>
    public void Rewrite(ComposedScene edited)
    {
        _globalLights = _content.Suns(edited);
        Lights.Rewrite(edited);
        if (_voxels is not { Window.IsWanted: false } || Marked(edited) == 0)
            return;
        _voxels.Window.IsWanted = true;
        _log.WriteLine("gi: real-time probes on: a lamp now has light.changes (the indirect light follows once its voxels are there; 有灯标记了会变，实时间接光自动打开)");
    }

    public void Update(StreamedGeometry target, CameraPose camera)
    {
        _target = target;
        _frame++;
        Objects.Show(target);
        if (!(Vector3.Distance(camera.Position, _selectedAt) < ReselectDistance))
            Select(camera.Position);
        var wait = _waitForAll || _frame == 1;
        _rain?.Update(target, camera.Position, wait);
        _moisture?.Update(target, camera.Position, wait);
        _probes?.Update(target, camera.Position, wait);
        if (_voxels is { Window.IsWanted: false } && Lights.FirstChanged is { } lamp)
        {
            _voxels.Window.IsWanted = true;
            _log.WriteLine($"gi: real-time probes on: {lamp.Name} is no longer as baked (the indirect light follows once its voxels are there; 灯变了，实时间接光自动打开)");
            if (lamp.IsByGame)
                _log.WriteLine($"gi: hint: the game changes {lamp.Name}, which has no light.changes; write entity.{lamp.Name}.light.changes = 1 and the real-time probes are on when the world is opened (这盏灯被游戏改了但没标记会变，写上 light.changes = 1 就不用等)");
        }
        if (_voxels is { Window.IsWanted: true })
            _voxelTiles!.Update(target, camera.Position, wait, _waitForAll);
        Advance(target, wait);
        while (wait && (_unfinished.Count > 0 || _meshLoads.Count > 0 || _textureLoads.Count > 0))
        {
            WaitForAny();
            Advance(target, true);
        }
        _parts.Collect(_frame);
        _materials.Collect(_frame);
        _meshes.Collect(_frame);
        _textures.Collect(_frame);
        if (_changed)
            Show(target, camera.Position);
        if (Lights.TakeChanged() || _changed)
            ShowLights(camera.Position);
        _changed = false;
        Report(target);
    }

    public void Release(StreamedGeometry target)
    {
        target.Visible.Clear();
        _wanted.Clear();
        _unfinished.Clear();
        _meshLoads.Clear();
        _textureLoads.Clear();
        _parts.Clear();
        _materials.Clear();
        _meshes.Clear();
        _textures.Clear();
        _rain?.Window.Clear();
        _moisture?.Window.Clear();
        _probes?.Probes.Window.Clear();
        _voxels?.Window.Clear();
        Stop();
        _target = null;
        _frame = 0;
        _selectedAt = new Vector3(float.NaN);
        Scene.Lights.Clear();
        Scene.Lights.AddRange(_globalLights);
        _partLights.Clear();
        Scene.Decals.Clear();
        _dressing?.Reset();
        _changed = true;
    }

    /// <summary>Gives up what is derived in the background; a next picture starts it again.</summary>
    public void Stop()
    {
        _probes?.Probes.Stop();
        _voxels?.Stop();
    }

    private static List<Material> Materials(RegionContent region, string assetRoot, Palette palette, bool allowGaps)
    {
        // A scene of its own, so that the .materials file beside the region file is checked against this region only.
        var own = new Scene(region.Region.Name) { AssetRoot = assetRoot };
        own.Materials.AddRange(region.Index.Materials);
        MaterialsFile.ApplyIfPresent(own, region.Region.File.Path, palette, allowGaps);
        // Texture indices count into the region, whose textures are streamed; the scene has none of its own.
        return [.. own.Materials.Select(material => material with { BaseColorTexture = -1, NormalTexture = -1, OcclusionTexture = -1, MetallicRoughnessTexture = -1 })];
    }

    private void Select(Vector3 camera)
    {
        _selectedAt = camera;
        for (var i = 0; i < _content.Parts.Count; i++)
        {
            var info = _content.Parts[i];
            if (!info.IsDrawn)
                continue;
            var distance = CellId.BoxDistance(camera, info.Min, info.Max);
            var view = _content.Regions[info.Region].Region.ViewDistance;
            var isWanted = _wanted.TryGetValue(i, out var current);
            if (!isWanted && distance <= view)
                _wanted.Add(i, Acquire(i, info));
            else if (isWanted && distance > view + KeepMargin)
            {
                _wanted.Remove(i);
                if (_parts.Get(current)?.Cards is { } cards)
                    cards.IsShown = false;
                _parts.Release(current, _frame);
                _changed = true;
            }
        }
        _changed |= _tooManyLights || _dressing is { TooMany: true };
    }

    private ResourceHandle Acquire(int index, PartInfo info)
    {
        var handle = _parts.Acquire(index, out var created);
        _changed = true;
        if (!created)
            return handle;
        var part = new PartView { Info = info, Loading = _queue.Run(() => Load(index, info)), Freed = Free };
        _parts.TrySet(handle, part, 0);
        _unfinished.Add(part);
        return handle;
    }

    // On a loader thread.
    private (PartData Data, DressedPart? Dressing) Load(int index, PartInfo info)
    {
        var data = _content.LoadPart(info, true);
        var dressing = _dressing?.Prepare(index, info, data.Dressing);
        // The raw cards are not needed any more, and the data stays as long as the part.
        data.Dressing = null;
        return (data, dressing);
    }

    private void Free(PartView part)
    {
        part.Batch?.Dispose();
        part.Cards?.Dispose();
        _unfinished.Remove(part);
        foreach (var mesh in part.Meshes)
            _meshes.Release(mesh, _frame);
        foreach (var material in part.Materials)
            _materials.Release(material, _frame);
    }

    private void Free(MaterialView material)
    {
        material.Gpu.Dispose();
        _plain.Remove(material);
        foreach (var texture in material.Textures)
        {
            if (texture.IsValid)
                _textures.Release(texture, _frame);
        }
    }

    private void Advance(StreamedGeometry target, bool unlimited)
    {
        foreach (var part in _unfinished)
        {
            if (part.Data == null && part.Loading.IsCompleted)
                Begin(part, part.Loading.GetAwaiter().GetResult());
        }
        for (var i = 0; i < _meshLoads.Count && (unlimited || target.UploadedBytes < UploadPerFrame); i++)
        {
            var (handle, task) = _meshLoads[i];
            if (_meshes.IsLive(handle) && !task.IsCompleted)
                continue;
            _meshLoads.RemoveAt(i--);
            if (!_meshes.IsLive(handle))
                continue;
            var mesh = target.CreateMesh(task.GetAwaiter().GetResult());
            _meshes.TrySet(handle, mesh, mesh.Bytes);
        }
        for (var i = _unfinished.Count - 1; i >= 0; i--)
        {
            var part = _unfinished[i];
            if (part.Data == null || !part.Meshes.All(mesh => _meshes.Get(mesh) != null))
                continue;
            Finish(target, part, part.Data);
            _unfinished.RemoveAt(i);
        }
        for (var i = 0; i < _textureLoads.Count && (unlimited || target.UploadedBytes < UploadPerFrame); i++)
        {
            var (handle, task) = _textureLoads[i];
            if (_textures.IsLive(handle) && !task.IsCompleted)
                continue;
            _textureLoads.RemoveAt(i--);
            if (!_textures.IsLive(handle))
                continue;
            var texture = target.CreateTexture(task.GetAwaiter().GetResult());
            _textures.TrySet(handle, texture, texture.Bytes);
        }
        for (var i = _plain.Count - 1; i >= 0; i--)
        {
            var material = _plain[i];
            var set = material.Textures.Count(texture => texture.IsValid && _textures.Get(texture) != null);
            if (set == material.TexturesSet)
                continue;
            material.TexturesSet = set;
            material.Gpu.Dispose();
            material.Gpu = Create(target, material.Index, material.Textures);
            _changed = true;
            if (set == material.Textures.Count(texture => texture.IsValid))
                _plain.RemoveAt(i);
        }
    }

    // Data of the part is here: ask for its meshes and materials.
    private void Begin(PartView part, (PartData Data, DressedPart? Dressing) loaded)
    {
        var data = loaded.Data;
        part.Data = data;
        part.Dressing = loaded.Dressing;
        part.Meshes = [.. data.Instances.Select(instance => instance.Mesh).Distinct(StringComparer.Ordinal).Select(key =>
        {
            var handle = _meshes.Acquire(key, out var created);
            if (created)
                _meshLoads.Add((handle, _queue.Run(() => _content.LoadMesh(key))));
            return handle;
        })];
        part.MaterialIndices = [.. data.Instances.Select(instance => instance.Material).Distinct()];
        part.Materials = [.. part.MaterialIndices.Select(index => AcquireMaterial(part.Info.Region, index))];
    }

    private ResourceHandle AcquireMaterial(int region, int index)
    {
        var global = _firstMaterial[region] + index;
        var handle = _materials.Acquire(global, out var created);
        if (!created)
            return handle;
        var content = _content.Regions[region].Index;
        var material = content.Materials[index];
        ResourceHandle[] textures = [AcquireTexture(content, material.BaseColorTexture), AcquireTexture(content, material.NormalTexture), AcquireTexture(content, material.OcclusionTexture)];
        var view = new MaterialView { Index = global, Textures = textures, Gpu = Create(_target!, global, textures), TexturesSet = textures.Count(texture => texture.IsValid && _textures.Get(texture) != null), Freed = Free };
        _materials.TrySet(handle, view, 0);
        if (view.TexturesSet < textures.Count(texture => texture.IsValid))
            _plain.Add(view);
        return handle;
    }

    private ResourceHandle AcquireTexture(RegionIndex region, int index)
    {
        if (index < 0)
            return default;
        var key = region.Textures[index].Key;
        var handle = _textures.Acquire(key, out var created);
        if (created)
            _textureLoads.Add((handle, _queue.Run(() => _content.LoadTexture(key))));
        return handle;
    }

    private StreamedMaterial Create(StreamedGeometry target, int index, ResourceHandle[] textures) => target.CreateMaterial(index, Texture(textures[0]), Texture(textures[1]), Texture(textures[2]));

    private StreamedTexture? Texture(ResourceHandle handle) => handle.IsValid ? _textures.Get(handle) : null;

    private void Finish(StreamedGeometry target, PartView part, PartData data)
    {
        var meshes = part.Meshes.Select(handle => _meshes.Get(handle)!).ToArray();
        var meshOrder = data.Instances.Select(instance => instance.Mesh).Distinct(StringComparer.Ordinal).Select((key, index) => (key, index)).ToDictionary(pair => pair.key, pair => pair.index, StringComparer.Ordinal);
        var draws = data.Instances.Select(instance => new StreamedDraw(meshes[meshOrder[instance.Mesh]], Array.IndexOf(part.MaterialIndices, instance.Material), instance.World, instance.BaseColor)).ToArray();
        part.Batch = target.CreateBatch(draws, part.MaterialIndices.Select(index => _firstMaterial[part.Info.Region] + index).ToArray(), part.Info.Min, part.Info.Max);
        if (part.Dressing is { Runs.Length: > 0 } dressing)
            part.Cards = target.CreateCards(dressing.Runs);
        _changed = true;
    }

    private void WaitForAny()
    {
        foreach (var part in _unfinished)
        {
            if (part.Data == null)
            {
                part.Loading.GetAwaiter().GetResult();
                return;
            }
        }
        if (_meshLoads.Count > 0)
            _meshLoads[0].Task.GetAwaiter().GetResult();
        else if (_textureLoads.Count > 0)
            _textureLoads[0].Task.GetAwaiter().GetResult();
    }

    // Draw list, lights and dressing of the parts that are wanted and ready, in world order, so a picture does not depend on what loaded first.
    private void Show(StreamedGeometry target, Vector3 camera)
    {
        target.Visible.Clear();
        _partLights.Clear();
        _decalParts.Clear();
        _shown = 0;
        _cards = 0;
        foreach (var handle in _wanted.Values)
        {
            var part = _parts.Get(handle)!;
            if (part.Batch == null)
                continue;
            _shown++;
            for (var i = 0; i < part.Materials.Length; i++)
                part.Batch.Materials[i] = _materials.Get(part.Materials[i])!.Gpu;
            if (part.Materials.Length > 0)
                target.Visible.Add(part.Batch);
            _partLights.AddRange(part.Data!.Lights);
            if (part.Cards != null)
                part.Cards.IsShown = true;
            _cards += part.Dressing?.Cards ?? 0;
            if (part.Dressing is { Decals.Length: > 0 } dressing)
                _decalParts.Add(dressing);
        }
        target.MarkVisibleChanged();
        _dressing?.Show(target, _decalParts, camera);
    }

    // Also when a lamp moves, in every frame: allocates only while the lists grow.
    private void ShowLights(Vector3 camera)
    {
        _lights.Clear();
        foreach (var light in _partLights)
        {
            if (!Lights.Replaces(light))
                _lights.Add((Vector3.Distance(camera, light.Position), light));
        }
        Lights.AddTo(_lights, camera);
        var room = Scene.MaxLights - _globalLights.Length;
        var tooMany = _lights.Count > room;
        if (tooMany && !_tooManyLights)
            _log.WriteLine($"stream: {_lights.Count} lights in view distance, only the nearest {room} shine");
        _tooManyLights = tooMany;
        Scene.Lights.Clear();
        Scene.Lights.AddRange(_globalLights);
        if (tooMany)
            _lights.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
        for (var i = 0; i < Math.Min(_lights.Count, room); i++)
            Scene.Lights.Add(_lights[i].Light);
        if (_voxels == null)
            return;
        Lights.WriteTo(_voxels.Window);
    }

    private void Report(StreamedGeometry target)
    {
        var over = target.Bytes > GpuBudget;
        if (over && !Stats.OverBudget)
            _log.WriteLine($"stream: warning: {target.Bytes >> 20} MB of streamed meshes and textures, the budget is {GpuBudget >> 20} MB");
        var resources = _parts.Count + _materials.Count + _meshes.Count + _textures.Count;
        var references = _parts.References + _materials.References + _meshes.References + _textures.References;
        Stats = new PresentationStats(_wanted.Count, _shown, resources, references, target.UploadedBytes, target.Bytes, over, _cards, Scene.Decals.Count);
    }
}
