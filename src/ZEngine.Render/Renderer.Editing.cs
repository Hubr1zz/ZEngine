#if DEBUG
namespace ZEngine.Render;

/// <summary>Editor (development builds): the scene can be swapped, and the probe bake is done outside (in the background).</summary>
public sealed partial class Renderer
{
    /// <summary>
    /// While true <see cref="PrepareProbes"/> bakes nothing: the host bakes when it suits and hands the grid to
    /// <see cref="UploadProbes"/>; until then the previous grid stays.
    /// </summary>
    public bool ProbesFromHost { get; set; }

    /// <summary>
    /// Draws <paramref name="fresh"/> (made by <see cref="SceneLoader.Update"/>, or the next scene of a play session) from
    /// the next frame on. False when it needs a new renderer: it has more instances or materials than fit, or another
    /// field, dressing or rain map. Nothing changes then, nor when its meshes are too large (<see cref="MeshPoolFullException"/>).
    /// </summary>
    public bool ReplaceScene(Scene fresh)
    {
        var current = _scene.Scene;
        if (!_scene.Fits(fresh) || fresh.Field != current.Field || fresh.DecalAtlas != current.DecalAtlas || fresh.Weathering != current.Weathering || fresh.Moisture != current.Moisture || fresh.MoistureWindow != current.MoistureWindow || fresh.DressingRoom != current.DressingRoom || fresh.ProbeWindow != current.ProbeWindow || fresh.Rain != current.Rain || fresh.RainWindow != current.RainWindow || fresh.DrawInstances.Count != current.DrawInstances.Count)
            return false;
        fresh.EnsureLight(TextWriter.Null);
        _scene.Replace(fresh);
        _graph.Find<GeometryPass>().SceneReplaced(_graph);
        _graph.Find<ShadowPass>().SceneReplaced();
        if (fresh.Particles != current.Particles)
        {
            var particles = new ParticlePass(_scene, _shadows, _froxels, _rain, _clock);
            _graph.Replace(_particlePass, particles);
            _particlePass = particles;
            _rainEmitters = RainEmitters.Create(fresh);
        }
        ResolveAtmosphereRows();
        UseBounds(fresh);
        _postZones = PostZones.FromScene(fresh.Source);
        return true;
    }

    /// <summary>Vertex and index buffers of all meshes, for passes of the editor (ranges in <see cref="MeshRanges"/>).</summary>
    public MeshPool MeshPool => _scene.Pool;

    /// <summary>Pool range of every scene mesh, by mesh index of the scene.</summary>
    public IReadOnlyList<MeshRange> MeshRanges => _scene.MeshRanges;

    /// <summary>Hardware depth of the last frame, for passes of the editor that draw into the finished picture.</summary>
    public GpuTexture SceneDepth => _graph.Texture("depth");

    /// <summary>Shows a grid baked by the host; null = none.</summary>
    public void UploadProbes(ProbeVolume? volume) => _scene.Probes.Upload(volume);
}
#endif
