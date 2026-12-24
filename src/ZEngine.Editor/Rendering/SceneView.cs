using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.WebGPU;

namespace ZEngine.Editor;

/// <summary>
/// Keeps the renderer showing the open scene. Every change of the text gives a new <see cref="Scene"/> from cached models,
/// swapped into the running renderer; a new renderer is only made for parts that are built once (field, dressing, rain
/// map), and not while something is dragged. The light follows in the background (<see cref="LightBaker"/>).
/// </summary>
public sealed class SceneView : IDisposable
{
    private readonly GpuDevice _gpu;
    private readonly WGPUTextureFormat _format;
    private readonly SceneBuilder _builder;
    private readonly RenderSettings _settings;
    private readonly string _bakeDirectory;
    private readonly TextWriter _log;
    private readonly SceneCache _cache = new() { Broken = [] };
    private ComposedScene _shown;
    private string _particleText;
    private string _lightKey = "";
    private string _placement = "";
    private bool _stale;
    private bool _isEmpty;
    private Scene? _streamed;
    private ProbeVolume? _probes;
    private RegionPalettes? _ownPalettes;

    public SceneView(GpuDevice gpu, WGPUTextureFormat format, SceneBuilder builder, RenderSettings settings, string bakeDirectory, ComposedScene scene, TextWriter log)
    {
        _gpu = gpu;
        _format = format;
        _builder = builder;
        _settings = settings;
        _bakeDirectory = bakeDirectory;
        _log = log;
        _shown = scene;
        _particleText = SceneLoader.ParticleText(scene);
        Light = new LightBaker(builder, CopySettings, bakeDirectory);
        Scene = LoadAtStart(scene);
        try
        {
            Renderer = NewRenderer(Scene);
        }
        catch (MeshPoolFullException e)
        {
            Scene = Empty(scene, e);
            Renderer = NewRenderer(Scene);
        }
        if (!_isEmpty)
            NoteLight(now: true);
    }

    public Renderer Renderer { get; private set; }

    /// <summary>The open scene as it would be drawn: what picking works on. Drawn now, unless <see cref="IsStreamed"/>.</summary>
    public Scene Scene { get; private set; }

    public LightBaker Light { get; }

    /// <summary>The picture is the one of a streamed world that is being played (<see cref="ShowStreamed"/>).</summary>
    public bool IsStreamed => _streamed != null;

    /// <summary>Why the last change is not shown (an asset does not load), or null.</summary>
    public string? Error { get; private set; }

    /// <summary>The models that are missing or cannot be read, as a message, or null. The rest of the scene is shown.</summary>
    public string? BrokenModels { get; private set; }

    /// <summary>A new <see cref="Renderer"/> replaced the old one.</summary>
    public event Action<Renderer>? RendererReplaced;

    /// <summary>The palettes the scene's text gives its regions, also while others are previewed.</summary>
    public RegionPalettes RegionPalettes => _ownPalettes ?? Scene.RegionPalettes;

    /// <summary>Shows <paramref name="scene"/>; with <paramref name="dragging"/> everything that costs more than a frame waits for the last call.</summary>
    public void Show(ComposedScene scene, bool dragging)
    {
        if (scene == _shown && !_stale)
            return;
        PreviewPalettes(null);
        try
        {
            Update(scene, dragging);
            Error = null;
            NoteBroken();
        }
        catch (Exception e) when (IsContentError(e))
        {
            // The previous picture stays; the next edit tries again.
            Error = e.Message;
            _shown = scene;
        }
    }

    /// <summary>Call once per frame: takes a finished bake. A streamed world bakes its regions itself, so nothing starts meanwhile.</summary>
    public void Poll(bool dragging)
    {
        if (!Light.Poll(dragging || _stale || IsStreamed, out var volume))
            return;
        _probes = volume;
        if (!IsStreamed)
            Renderer.UploadProbes(volume);
    }

    /// <summary>Parameters the bake depends on may have changed.</summary>
    public void SettingsChanged() => NoteLight(now: false);

    /// <summary>The palettes changed: materials and light follow.</summary>
    public void PalettesChanged(PaletteSet palettes)
    {
        _ownPalettes = null;
        (Scene.PaletteOpen, Scene.PaletteClosed, Scene.RegionPalettes) = palettes;
        Renderer.SetPalettes(palettes);
        NoteLight(now: false);
    }

    /// <summary>Draws the regions with other palettes until it is called with null or the scene changes; nothing else follows.</summary>
    public void PreviewPalettes(RegionPalettes? regions)
    {
        if (regions == null && _ownPalettes == null)
            return;
        var own = RegionPalettes;
        Renderer.SetPalettes(new PaletteSet(Scene.PaletteOpen, Scene.PaletteClosed, regions ?? own));
        Scene.RegionPalettes = regions ?? own;
        _ownPalettes = regions == null ? null : own;
    }

    /// <summary>Draws what a play session adds to the scene (creatures, markers) until the next <see cref="Show"/>.</summary>
    public void ShowPlay(Scene scene)
    {
        _stale = true;
        Use(scene, swap: true);
    }

    /// <summary>Draws a scene that loads by itself (a streamed world being played) until <see cref="EndStreamed"/>; <see cref="Scene"/> still follows the edits.</summary>
    public void ShowStreamed(Scene scene)
    {
        Draw(scene);
        _streamed = scene;
    }

    /// <summary>Draws the open scene again; before the source of the streamed one is closed.</summary>
    public void EndStreamed()
    {
        if (_streamed == null)
            return;
        _streamed = null;
        Draw(Scene);
        _stale = true;
    }

    /// <summary>A scene like the drawn one that a play session may add instances to.</summary>
    public Scene CopyForPlay() => _builder.Update(_shown, Scene, _cache, TextWriter.Null) ?? Load(_shown);

    private void Update(ComposedScene scene, bool dragging)
    {
        var fresh = _isEmpty ? null : _builder.Update(scene, Scene, _cache, _log);
        if (fresh == null && dragging)
        {
            _stale = true;
            return;
        }
        var particleText = SceneLoader.ParticleText(scene);
        var renewParticles = particleText != _particleText;
        var whole = fresh == null || (renewParticles && Scene.Rain != null) || (Scene.Rain != null && Placement(fresh) != _placement);
        _stale = dragging && (renewParticles || whole);
        _shown = scene;
        if (whole && !dragging)
        {
            Use(Load(scene), swap: false);
            _isEmpty = false;
            _particleText = particleText;
            NoteLight(now: false);
            return;
        }
        if (renewParticles && !dragging)
            _builder.RenewParticles(fresh!, TextWriter.Null);
        Use(fresh!, swap: true);
        if (!dragging)
            _particleText = particleText;
        NoteLight(now: false);
    }

    // Scene stays the drawn one when this throws. During a streamed picture nothing is drawn from it, but EndStreamed will.
    private void Use(Scene scene, bool swap)
    {
        if (_streamed != null)
            MeshPool.Require(scene.Meshes, _gpu.MaxBufferSize);
        else if (!swap || !Renderer.ReplaceScene(scene))
            Draw(scene);
        Scene = scene;
    }

    /// <summary>Content that cannot be loaded or shown, as opposed to a mistake in the code.</summary>
    internal static bool IsContentError(Exception e) => e is IOException or InvalidDataException or FormatException or ArgumentException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException;

    private void NoteBroken() => BrokenModels = _cache.Broken!.Count == 0 ? null : $"模型没有显示：{string.Join("；", _cache.Broken.Select(model => model.Key.Length == 0 ? "有模型组件还没选文件" : $"{model.Key}（{model.Value}）"))}";

    // A scene whose assets do not load must still open, or it could not be repaired here.
    private Scene LoadAtStart(ComposedScene scene)
    {
        try
        {
            var loaded = Load(scene);
            NoteBroken();
            return loaded;
        }
        catch (Exception e) when (IsContentError(e))
        {
            return Empty(scene, e);
        }
    }

    private Scene Empty(ComposedScene scene, Exception reason)
    {
        Error = reason.Message;
        _isEmpty = true;
        var file = scene.Files[0];
        return Load(ComposedScene.Compose([SceneFile.Create(file.Path, file.Registry)], new PrefabLibrary(file.Registry)));
    }

    private Scene Load(ComposedScene scene)
    {
        var loaded = _builder.Load(scene, _cache, _log);
        loaded.HasHeadroom = true;
        return loaded;
    }

    private void Draw(Scene scene)
    {
        scene.HasHeadroom = true;
        var fresh = NewRenderer(scene);
        fresh.Overlay = Renderer.Overlay;
        Renderer.Dispose();
        Renderer = fresh;
        if (_probes != null && scene.Streamed == null)
            fresh.UploadProbes(_probes);
        RendererReplaced?.Invoke(fresh);
    }

    private Renderer NewRenderer(Scene scene) => new(_gpu, scene, _format, _log, _bakeDirectory) { ProbesFromHost = true };

    // Everything that moves the light: where the meshes stand, the lights, the bake parameters.
    private void NoteLight(bool now)
    {
        // A streamed world has no probes, so its editor shows none.
        if (SceneBuilder.IsWorld(_shown))
        {
            if (_lightKey.Length == 0)
                return;
            // What was shown before (a prefab of it) had some.
            _lightKey = "";
            Light.Stop();
            Renderer.UploadProbes(null);
            return;
        }
        _placement = Placement(Scene);
        var key = ProbeCache.BakeKey(_settings, Scene.Lights, Scene.PaletteOpen) + ProbeCache.LightKey(Scene.Lights) + _placement + (_settings.ProbeEnabled ? "on" : "off");
        if (key == _lightKey)
            return;
        _lightKey = key;
        Light.Request(_shown, now);
    }

    private static string Placement(Scene scene)
    {
        var hash = new HashCode();
        for (var i = 0; i < scene.PlacedInstances; i++)
        {
            var instance = scene.Instances[i];
            hash.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(scene.Meshes[instance.MeshIndex]));
            hash.Add(instance.World);
            hash.Add(scene.Materials[instance.MaterialIndex].Name);
        }
        return $"{scene.PlacedInstances}:{hash.ToHashCode()}";
    }

    private RenderSettings CopySettings() => _settings.Copy();

    public void Dispose()
    {
        Light.Dispose();
        Renderer.Dispose();
    }
}
