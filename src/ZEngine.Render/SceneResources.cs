using System.Numerics;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// GPU copies of a scene (meshes in the <see cref="MeshPool"/>, instance slots and runs in <see cref="Draws"/>, materials,
/// textures) plus per-frame buffers, shared by all passes.
/// </summary>
public sealed unsafe partial class SceneResources : IDisposable
{
    /// <summary>1x1 textures bound for missing material textures.</summary>
    public enum DefaultTexture
    {
        /// <summary>Base color: white (sRGB).</summary>
        White = 0,
        /// <summary>Normal map: (0.5, 0.5, 1).</summary>
        FlatNormal = 1,
        /// <summary>Occlusion: white (linear).</summary>
        WhiteLinear = 2,
    }

    /// <summary>Pool room a streamed world starts with (vertex / index bytes); it doubles when full.</summary>
    private const ulong StreamedVertexBytes = 16UL << 20;
    private const ulong StreamedIndexBytes = 8UL << 20;

    private readonly GpuDevice _gpu;
    private readonly List<MeshRange> _ranges = [];
    private readonly List<MeshRange[]> _lodRanges = [];
    private readonly List<GpuTexture> _textures = [];
    private readonly GpuTexture[] _defaults;
    private readonly GpuTexture? _decalAtlas;
    private readonly GpuTexture _moisture;
    private readonly GpuDecal[] _decals;

    public SceneResources(GpuDevice gpu, Scene scene)
    {
        _gpu = gpu;
        Scene = scene;
        // A fixed scene gets a pool of exactly its meshes; a streamed world room to start with. First of all, as it throws
        // for a scene that is too large.
        Pool = scene.Streamed == null ? new MeshPool(gpu, scene.Meshes) : new MeshPool(gpu, scene.Meshes, (uint)(StreamedVertexBytes / Mesh.Stride), (uint)(StreamedIndexBytes / sizeof(uint)));
        var uploaded = new Dictionary<Mesh, MeshRange>(ReferenceEqualityComparer.Instance);
        AddRanges(scene, uploaded);

        var materials = new GpuMaterial[Capacity(scene, scene.Materials.Count, 256)];
        materials[0] = new GpuMaterial { AverageColor = Vector3.One, NormalScale = 1f, OcclusionStrength = 1f, SmallAoStrength = 1f };
        for (var i = 0; i < scene.Materials.Count; i++)
            materials[i] = ToGpu(scene.Materials[i]);
        MaterialBuffer = gpu.CreateBuffer<GpuMaterial>("materials", materials, WGPU.WGPUBufferUsage_Storage);
        MaterialBufferSize = (ulong)(materials.Length * sizeof(GpuMaterial));

        _decals = new GpuDecal[Math.Max(scene.DressingRoom?.Decals ?? scene.Decals.Count, 1)];
        DecalBufferSize = (ulong)(_decals.Length * sizeof(GpuDecal));
        DecalBuffer = gpu.CreateBuffer("decals", DecalBufferSize, WGPU.WGPUBufferUsage_Storage);
        WriteDecals();

        // Layer 2 material mask: weathering uniform (Enabled = 0 without weathering.*). The baked moisture field is the
        // scene's one copy, also read by the lighting pass (1x1x1 dry without moisture.*).
        WeatheringBuffer = gpu.CreateBuffer<GpuWeathering>("weathering", [scene.Weathering?.Uniform ?? default], WGPU.WGPUBufferUsage_Uniform);
        var textureUsage = WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopyDst;
        var moisture = scene.Moisture;
        MoistureBuffer = gpu.CreateBuffer("moisture.uniforms", (ulong)sizeof(GpuMoisture), WGPU.WGPUBufferUsage_Uniform);
        if (scene.MoistureWindow != null)
        {
            const int side = MoistureWindow.Side * MoistureWindow.TileCells;
            _moisture = GpuTexture.Create3D(gpu, "moisture", side, MoistureWindow.Levels * MoistureWindow.TileCells, side, WGPUTextureFormat.R8Unorm, textureUsage);
        }
        else
        {
            _moisture = GpuTexture.Create3D(gpu, "moisture", moisture?.Width ?? 1, moisture?.Height ?? 1, moisture?.Depth ?? 1, WGPUTextureFormat.R8Unorm, textureUsage);
            _moisture.Upload3D(gpu, moisture?.Texels ?? [0], 1);
        }
        gpu.Write(MoistureBuffer, moisture == null ? default : new GpuMoisture { Min = moisture.BoundsMin, Present = 1f, InverseSize = Vector3.One / (moisture.BoundsMax - moisture.BoundsMin) });
        MoistureSampler = GpuHelpers.CreateSampler(gpu, "moisture.sampler"u8, scene.MoistureWindow != null ? WGPUAddressMode.Repeat : WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest);

        LightBufferSize = (ulong)(Scene.MaxLights * sizeof(GpuLight));
        LightBuffer = gpu.CreateBuffer("lights", LightBufferSize, WGPU.WGPUBufferUsage_Storage);

        FrameBuffer = gpu.CreateBuffer("frame", (ulong)sizeof(FrameUniforms), WGPU.WGPUBufferUsage_Uniform);
        FogBuffer = gpu.CreateBuffer("fog", (ulong)sizeof(FogUniforms), WGPU.WGPUBufferUsage_Uniform);
        Palette = new PaletteTexture(gpu);
        Palette.Upload(scene.PaletteOpen, scene.PaletteClosed, scene.RegionPalettes);
        Probes = new ProbeResources(gpu, scene.ProbeWindow, scene.GiWindow != null);

        foreach (var image in scene.Textures)
            _textures.Add(Upload(gpu, image));
        _defaults =
        [
            Upload(gpu, TextureImage.FromRgba("default.white", [255, 255, 255, 255], 1, 1, true)),
            Upload(gpu, TextureImage.FromRgba("default.normal", [128, 128, 255, 255], 1, 1, TextureUsage.Normal)),
            Upload(gpu, TextureImage.FromRgba("default.white_linear", [255, 255, 255, 255], 1, 1, false)),
        ];
        if (scene.DecalAtlas != null)
            _decalAtlas = Upload(gpu, scene.DecalAtlas);
        MaterialSampler = GpuHelpers.CreateSampler(gpu, "material.sampler"u8, WGPUAddressMode.Repeat, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Linear, anisotropy: 8);
        var slots = Capacity(scene, scene.Instances.Sum(instance => 1 + scene.Meshes[instance.MeshIndex].Lods.Count), 2048);
        if (scene.Streamed != null)
            slots = Math.Max(slots, 4096);
        Draws = new MeshDrawResources(gpu, this, (uint)slots);
        Draws.LoadStatic();
    }

    /// <summary>Exchanges <see cref="FrameBuffer"/> and <see cref="FogBuffer"/> with those of another view; call it again to put them back.</summary>
    internal void SwapView(ref WGPUBufferImpl* frame, ref WGPUBufferImpl* fog)
    {
        var ownFrame = FrameBuffer;
        FrameBuffer = frame;
        frame = ownFrame;
        var ownFog = FogBuffer;
        FogBuffer = fog;
        fog = ownFog;
    }

    /// <summary>Vertex and index buffers of every mesh (scene meshes and streamed ones).</summary>
    public MeshPool Pool { get; private set; }

    /// <summary>Pool range of scene mesh i (empty when the mesh has no triangles).</summary>
    public IReadOnlyList<MeshRange> MeshRanges => _ranges;

    /// <summary>Pool range of <paramref name="level"/> of scene mesh <paramref name="mesh"/> (0 = the mesh itself, see <see cref="Mesh.Lods"/>).</summary>
    public MeshRange RangeOf(int mesh, int level) => level == 0 ? _ranges[mesh] : _lodRanges[mesh][level - 1];

    /// <summary>Instance slots, run table and cull state of the mesh draws.</summary>
    public MeshDrawResources Draws { get; }

    /// <summary>The pool range of <paramref name="mesh"/>, uploaded once per mesh object.</summary>
    private MeshRange Add(Dictionary<Mesh, MeshRange> uploaded, Mesh mesh)
    {
        if (uploaded.TryGetValue(mesh, out var range))
            return range;
        range = Pool.Add(mesh);
        uploaded.Add(mesh, range);
        return range;
    }

    private void AddRanges(Scene scene, Dictionary<Mesh, MeshRange> uploaded)
    {
        _ranges.Clear();
        _lodRanges.Clear();
        foreach (var mesh in scene.Meshes)
        {
            _ranges.Add(Add(uploaded, mesh));
            _lodRanges.Add([.. mesh.Lods.Select(lod => Add(uploaded, lod))]);
        }
    }

    /// <summary>Buffer entries for <paramref name="count"/> used ones: at least one, with room to grow when the scene asks for it.</summary>
    private static int Capacity(Scene scene, int count, int headroom)
    {
        if (!scene.HasHeadroom)
            return Math.Max(count, 1);
        return Math.Max(count * 2, headroom);
    }

    /// <summary>
    /// Moves instance <paramref name="index"/>: updates <see cref="Scene"/>, uploads its slots (record and bounding sphere)
    /// and makes it a moving instance with motion vectors of its own (<see cref="MeshDrawResources.MoveInstance"/>).
    /// <paramref name="teleport"/>: it did not travel to the new place, so the next frame gives it no motion.
    /// </summary>
    public void SetInstanceTransform(int index, Matrix4x4 world, bool teleport = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Scene.Instances.Count);
        var instance = Scene.Instances[index] with { World = world };
        Scene.Instances[index] = instance;
        Draws.MoveInstance(index, instance, Scene.Meshes[instance.MeshIndex], teleport);
    }

    /// <summary>First slot of scene instance <paramref name="index"/> in <see cref="Draws"/>.</summary>
    public uint SlotOf(int index) => Draws.SlotOf(index);

    private static uint MaterialFlags(Material material)
    {
        var flags = 0u;
        if (material.Foliage)
            flags |= GpuMaterial.FoliageFlag;
        if (material.Shading == ShadingModel.Lit)
            flags |= GpuMaterial.LitFlag;
        if (material.Emissive && material.EmissiveKind == EmissiveKind.Sky)
            flags |= GpuMaterial.SkyFlag;
        if (material.Hatch)
            flags |= GpuMaterial.HatchFlag;
        if (material.HatchAlongU)
            flags |= GpuMaterial.HatchAlongUFlag;
        if (material.Foliage || material.Outline == OutlineGroup.Foliage)
            flags |= GpuMaterial.OutlineFoliageFlag;
        else if (material.Outline == OutlineGroup.Decor)
            flags |= GpuMaterial.OutlineDecorFlag;
        return flags;
    }

    internal static GpuMeshInstance ToGpu(MeshInstance instance) => GpuMeshInstance.From(instance.World, instance.BaseColor, instance.MaterialIndex);

    private static GpuMaterial ToGpu(Material material) => new()
    {
        PaletteRow = material.PaletteRow,
        CoeffA = material.CoeffA,
        T = material.T,
        NormalScale = material.NormalScale,
        AverageColor = material.AverageColor,
        Emissive = material.Emissive ? 1u : 0u,
        OcclusionStrength = material.OcclusionStrength,
        SecondaryRow = material.SecondaryRow,
        SecondaryWeight = material.SecondaryWeight,
        SmallAoStrength = material.SmallAoStrength,
        Wetness = material.Wetness,
        RainDry = material.RainDry,
        Specular = material.Specular,
        Roughness = material.Roughness,
        BrushLight = material.Shading == ShadingModel.Lit ? material.BrushLight : 0f,
        Transmission = material.Transmission,
        TransmissionRow = material.TransmissionRow,
        TransmissionDepth = material.TransmissionDepth,
        EmissiveColor = material.EmissiveColor.GetValueOrDefault(),
        HasEmissiveColor = material.EmissiveColor.HasValue ? 1u : 0u,
        Flags = MaterialFlags(material),
        AlphaCutoff = material.AlphaCutoff,
        Wrap = material.Wrap,
        Wind = material.Wind,
        Weather = material.Weather,
    };

    /// <summary>Uploads all mips in the image's import format (RGBA8; the reserved BC formats are not produced yet).</summary>
    internal static GpuTexture Upload(GpuDevice gpu, TextureImage image)
    {
        var format = image.Format switch
        {
            TextureFormat.Rgba8UnormSrgb => WGPUTextureFormat.RGBA8UnormSrgb,
            TextureFormat.Rgba8Unorm => WGPUTextureFormat.RGBA8Unorm,
            _ => throw new NotSupportedException($"{image.Name}: texture format {image.Format} is not supported yet"),
        };
        var usage = WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopyDst;
        var texture = new GpuTexture(gpu, image.Name, image.Width, image.Height, format, usage, 1, image.Mips.Count);
        for (var level = 0; level < image.Mips.Count; level++)
        {
            var (width, height) = TextureImage.MipSize(image.Width, image.Height, level);
            texture.Upload(gpu, level, 0, image.Mips[level], width, height);
        }
        return texture;
    }

#if DEBUG
    /// <summary>
    /// Texture hot reload: uploads <paramref name="fresh"/> into the GPU texture of <paramref name="old"/> (a scene
    /// texture or the decal atlas) and puts it in the scene. Bind groups keep their views, so it only works when size,
    /// mip count and format match; otherwise returns the reason (a restart is needed) and changes nothing.
    /// </summary>
    public string? ReplaceTexture(TextureImage old, TextureImage fresh)
    {
        var index = Scene.Textures.IndexOf(old);
        GpuTexture? texture = null;
        if (index >= 0)
            texture = _textures[index];
        else if (ReferenceEquals(Scene.DecalAtlas, old))
            texture = _decalAtlas;
        if (texture == null)
            return "贴图不在当前场景中";
        if (fresh.Width != texture.Width || fresh.Height != texture.Height || fresh.Mips.Count != texture.MipLevels || fresh.Format != old.Format)
            return $"尺寸或格式改变（{old.Width}x{old.Height} → {fresh.Width}x{fresh.Height}），需要重建贴图和绑定组";
        for (var level = 0; level < fresh.Mips.Count; level++)
        {
            var (width, height) = TextureImage.MipSize(fresh.Width, fresh.Height, level);
            texture.Upload(_gpu, level, 0, fresh.Mips[level], width, height);
        }
        fresh.SourcePath = old.SourcePath;
        fresh.Reload = old.Reload;
        if (index >= 0)
            Scene.Textures[index] = fresh;
        else
            Scene.DecalAtlas = fresh;
        return null;
    }
#endif

    /// <summary>View of scene texture <paramref name="index"/>, or of the default when index is -1.</summary>
    public WGPUTextureViewImpl* TextureView(int index, DefaultTexture fallback)
    {
        if (index < 0)
            return _defaults[(int)fallback].View;
        return _textures[index].View;
    }

    /// <summary>Decal atlas view (white when the scene has no decal atlas).</summary>
    /// <summary>Uniform <see cref="GpuWeathering"/> of the layer 2 material mask.</summary>
    public WGPUBufferImpl* WeatheringBuffer { get; private set; }

    /// <summary>Moisture field (R8 3D): baked for a whole scene, the tiles of <see cref="MoistureWindow"/> in a streamed world, 1x1x1 zero without moisture.*.</summary>
    public WGPUTextureViewImpl* MoistureView => _moisture.View;

    /// <summary>Uniform <see cref="GpuMoisture"/>.</summary>
    public WGPUBufferImpl* MoistureBuffer { get; private set; }

    /// <summary>Linear; wraps around for the window of a streamed world, else clamps.</summary>
    public WGPUSamplerImpl* MoistureSampler { get; private set; }

    /// <summary>Writes a tile (x fastest, then y, then z) to its place in the texture of a streamed world.</summary>
    public void WriteMoistureTile((int X, int Y, int Z) tile, ReadOnlySpan<byte> texels)
    {
        var (x, y, z) = Scene.MoistureWindow!.Texel(tile);
        _moisture.UploadBox(_gpu, x, y, z, texels, MoistureWindow.TileCells, 1);
    }

    /// <summary>Tells the shaders where the window of a streamed world is this frame.</summary>
    public void UploadMoistureWindow()
    {
        if (Scene.MoistureWindow is not { } window)
            return;
        var texture = new Vector3(MoistureWindow.Side, MoistureWindow.Levels, MoistureWindow.Side) * window.TileSize;
        _gpu.Write(MoistureBuffer, new GpuMoisture { Present = 1f, InverseSize = Vector3.One / texture, Windowed = 1f, BoxMin = window.Min, BoxMax = window.Max, Base = window.Settings.Base, Height = window.Settings.Height });
    }

    public WGPUTextureViewImpl* DecalAtlasView => _decalAtlas != null ? _decalAtlas.View : _defaults[(int)DefaultTexture.WhiteLinear].View;

    /// <summary>Dressing decals (<see cref="GpuDecal"/>), one placeholder when there are none; the room for them in a streamed world.</summary>
    public WGPUBufferImpl* DecalBuffer { get; private set; }

    public ulong DecalBufferSize { get; }

    /// <summary>Uploads <see cref="Scene.Decals"/>, at most as many as there was room for at the start (<see cref="Scene.DressingRoom"/>).</summary>
    internal void WriteDecals()
    {
        var decals = Scene.Decals;
        if (decals.Count > _decals.Length)
            throw new InvalidOperationException($"{decals.Count} decals, but room for {_decals.Length}");
        for (var i = 0; i < decals.Count; i++)
        {
            var decal = decals[i];
            Matrix4x4.Invert(decal.World, out var inverse);
            _decals[i] = new GpuDecal { Model = decal.World, InvModel = inverse, Rect = decal.Rect, Weights = decal.Weights, CoreWeights = decal.CoreWeights };
        }
        _gpu.Write<GpuDecal>(DecalBuffer, 0, _decals.AsSpan(0, decals.Count));
    }

    /// <summary>Linear filtering with mips, repeat addressing, anisotropy 8.</summary>
    public WGPUSamplerImpl* MaterialSampler { get; private set; }

    /// <summary>D21 palette texture (open / closed layers, OKLab) and row attributes.</summary>
    public PaletteTexture Palette { get; }

    /// <summary>Baked probe grid (D22 indirect light), placeholders until a bake is uploaded; in a streamed world the tiles of <see cref="ProbeWindow"/>.</summary>
    public ProbeResources Probes { get; }

    public Scene Scene { get; private set; }

    public WGPUBufferImpl* FrameBuffer { get; private set; }

    /// <summary>fog.* / froxel.* / bloom.* uniforms (<see cref="FogUniforms"/>), written every frame.</summary>
    public WGPUBufferImpl* FogBuffer { get; private set; }

    public WGPUBufferImpl* MaterialBuffer { get; private set; }

    public ulong MaterialBufferSize { get; }

    public WGPUBufferImpl* LightBuffer { get; private set; }

    public ulong LightBufferSize { get; }

    /// <summary>Uploads this frame's light list (shadow and cookie fields filled by <see cref="ShadowSetup"/>).</summary>
    public void UploadLights(ReadOnlySpan<GpuLight> lights) => _gpu.Write(LightBuffer, 0, lights);

    public void Dispose()
    {
        Palette.Dispose();
        Probes.Dispose();
        foreach (var texture in _textures)
            texture.Dispose();
        _textures.Clear();
        foreach (var texture in _defaults)
            texture.Dispose();
        _decalAtlas?.Dispose();
        _moisture.Dispose();
        if (WeatheringBuffer != null)
            WGPU.BufferRelease(WeatheringBuffer);
        WeatheringBuffer = null;
        if (MoistureBuffer != null)
            WGPU.BufferRelease(MoistureBuffer);
        MoistureBuffer = null;
        if (MoistureSampler != null)
            WGPU.SamplerRelease(MoistureSampler);
        MoistureSampler = null;
        if (DecalBuffer != null)
            WGPU.BufferRelease(DecalBuffer);
        DecalBuffer = null;
        if (MaterialSampler != null)
            WGPU.SamplerRelease(MaterialSampler);
        MaterialSampler = null;
        Draws.Dispose();
        Pool.Dispose();
        _ranges.Clear();
        if (FrameBuffer != null)
            WGPU.BufferRelease(FrameBuffer);
        if (FogBuffer != null)
            WGPU.BufferRelease(FogBuffer);
        FogBuffer = null;
        if (MaterialBuffer != null)
            WGPU.BufferRelease(MaterialBuffer);
        if (LightBuffer != null)
            WGPU.BufferRelease(LightBuffer);
        FrameBuffer = null;
        MaterialBuffer = null;
        LightBuffer = null;
    }
}
