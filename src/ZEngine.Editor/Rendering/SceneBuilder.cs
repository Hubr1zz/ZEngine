using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;

namespace ZEngine.Editor;

/// <summary>
/// Makes the drawn <see cref="Scene"/> out of the composed text the way the game does: models, boxes, palettes, materials,
/// dressing, weathering, particles and rain. The one difference: a material the <c>.materials</c> file does not know yet
/// shows with default values instead of failing, because the file is completed on save.
/// </summary>
public sealed class SceneBuilder
{
    private readonly string _assetRoot;
    private readonly string? _paramsPath;
    private readonly string? _particleDirectory;
    private readonly ulong _seed;
    private readonly Func<ComposedScene, PaletteSet> _palettes;

    public SceneBuilder(string assetRoot, string? paramsPath, string? particleDirectory, ulong seed, Func<ComposedScene, PaletteSet> palettes)
    {
        _assetRoot = assetRoot;
        _paramsPath = paramsPath;
        _particleDirectory = particleDirectory;
        _seed = seed;
        _palettes = palettes;
    }

    public string AssetRoot => _assetRoot;

    /// <summary>The scene is made of regions and runs streamed.</summary>
    public static bool IsWorld(ComposedScene source) => source.Each<RegionComponent>().Any();

    /// <summary>The moisture keys of the parameter file as the last <see cref="Load(ComposedScene, SceneCache, TextWriter)"/> found them.</summary>
    public MoistureSettings? WorldMoisture { get; private set; }

    /// <summary>Adds what the host derives from the scene text and the render module does not know (procedural ground).</summary>
    public Action<Scene, ComposedScene>? AddExtras { get; init; }

    /// <summary>
    /// The parameter file as it is on disk now, or null without one. Only for the thread that also saves that file: a
    /// rename over a file another thread is closing is what <see cref="SafeFile"/> warns about.
    /// </summary>
    public ParamFile? ReadParams() => _paramsPath == null ? null : ParamFile.Load(_paramsPath);

    /// <summary>Everything from scratch; models come from <paramref name="cache"/> when it has them.</summary>
    public Scene Load(ComposedScene source, SceneCache cache, TextWriter log) => Load(source, cache, log, ReadParams());

    /// <summary><see cref="Load(ComposedScene, SceneCache, TextWriter)"/> with the parameters read earlier (<see cref="ReadParams"/>), for a background thread.</summary>
    public Scene Load(ComposedScene source, SceneCache cache, TextWriter log, ParamFile? file)
    {
        var scene = SceneLoader.Load(source, _assetRoot, log, cache);
        (scene.PaletteOpen, scene.PaletteClosed, scene.RegionPalettes) = _palettes(source);
        ApplyMaterials(scene, bytes => scene.AppendSource(bytes));
        // What a streamed world derives cell by cell or in a window around the camera (docs/场景格式.md 第 9 节) is only shown in play.
        var isWorld = IsWorld(source);
        if (!isWorld)
            DressingFile.ApplyIfPresent(scene, scene.SourcePath!, scene.PaletteOpen, log);
        AddExtras?.Invoke(scene, source);
        if (file == null)
            return scene;
        if (isWorld)
        {
            WorldMoisture = MoistureSettings.Read(file);
            RenewParticles(scene, file, log);
            return scene;
        }
        MoistureData.ApplyIfPresent(scene, file, log);
        Weathering.ApplyIfPresent(scene, file, scene.PaletteOpen, log);
        RenewParticles(scene, file, log);
        RainScene.ApplyIfPresent(scene, file, Path.GetDirectoryName(_paramsPath!)!, log);
        return scene;
    }

    /// <summary>The scene after an edit, or null when only <see cref="Load"/> gives it (<see cref="SceneLoader.Update"/>).</summary>
    public Scene? Update(ComposedScene source, Scene previous, SceneCache cache, TextWriter log)
    {
        var scene = SceneLoader.Update(source, previous, cache, log);
        if (scene == null)
            return null;
        scene.RegionPalettes = _palettes(source).Regions;
        ApplyMaterials(scene, _ => { });
        AddExtras?.Invoke(scene, source);
        return scene;
    }

    /// <summary>Reads the emitters, wind volumes and colliders of the scene's text again.</summary>
    public void RenewParticles(Scene scene, TextWriter log)
    {
        if (ReadParams() is { } file)
            RenewParticles(scene, file, log);
    }

    private void RenewParticles(Scene scene, ParamFile file, TextWriter log) => ParticleScene.ApplyIfPresent(scene, file, _seed, _particleDirectory, log);

    // Every file describes the materials of what is written in it.
    private static void ApplyMaterials(Scene scene, Action<byte[]> read)
    {
        foreach (var file in scene.Source!.Files)
        {
            var path = MaterialsFile.PathFor(file.Path);
            if (!File.Exists(path))
                continue;
            var bytes = File.ReadAllBytes(path);
            using var reader = new StreamReader(new MemoryStream(bytes));
            MaterialsFile.Apply(scene, MaterialsFile.Parse(reader.ReadToEnd(), path), scene.PaletteOpen, path, allowGaps: true, owner: file.Path);
            read(bytes);
        }
    }
}
