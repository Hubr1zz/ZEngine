using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using ZEngine.Core;
using ZEngine.Core.Scenes;

namespace ZEngine.Render;

public enum LightType
{
    Directional = 0,
    Point = 1,
    Spot = 2,
}

/// <summary>
/// Punctual light in glTF units: point/spot intensity in candela, directional in lux.
/// Direction is the direction the light travels (node -Z). Range 0 = infinite.
/// <paramref name="Tint"/> is the D22 dye strength: 0 (default, glTF has no such value) = the light only moves the
/// palette lookup position; above 0 its color times its direct light is added after the palette.
/// </summary>
public record struct Light(LightType Type, Vector3 Position, Vector3 Direction, Vector3 Color, float Intensity, float Range, float InnerConeAngle, float OuterConeAngle, float Tint = 0f)
{
    /// <summary>Entity name without <c>entity.</c>, or the glTF light or node name of an imported light.</summary>
    public string Name { get; init; } = "";

    /// <summary>Volumetric strength multiplier (glTF: extras vol_intensity, else 1).</summary>
    public float VolIntensity { get; init; } = 1f;

    /// <summary>Volumetric range in meters for point/spot lights, 0 = the light's range (glTF: extras vol_range, else 0).</summary>
    public float VolRange { get; init; }

    /// <summary>D22 secondary-row tendency of its bounce light: palette row name that the bake gives probes lit mostly by it; "" = none.</summary>
    public string BounceRow { get; init; } = "";

    /// <summary>
    /// Stands for light of the sky (light.follow_sky): it is dimmed by probe.sky_intensity of the atmosphere profiles, and its
    /// bounce light is in the sky part of the probes. The main light follows sun.intensity instead.
    /// </summary>
    public bool FollowsSky { get; init; }

    /// <summary>A point or spot light whose beam in the fog lights its surroundings (light.scatter_*): by the real-time probes, otherwise by its <see cref="IsGlow"/> light.</summary>
    public bool HasBeam { get; init; }

    /// <summary>
    /// Glow around the beam of another light (light.scatter_*): a weak point light that stands for what the air scatters.
    /// It has the name of that light, no shadow, is not in the fog and not in the probes, and goes out where real-time probes take the beam itself (<see cref="HasBeam"/>).
    /// </summary>
    public bool IsGlow { get; init; }
}

/// <summary>
/// D32 / D35 shading model of a material (.materials <c>shading</c>): <see cref="Palette"/> = D21 palette lookup,
/// <see cref="Lit"/> = texture color x colored light (the palette only colors its indirect light and weathering rows).
/// </summary>
public enum ShadingModel
{
    Palette,
    Lit,
}

/// <summary>
/// D24 kind of an emissive material (.materials <c>emissive_kind</c>): <see cref="Lamp"/> = fogged like any surface
/// (D35), <see cref="Sky"/> = sky panels and far openings, unfogged until the atmosphere profile's sky.fog exists.
/// </summary>
public enum EmissiveKind
{
    Lamp,
    Sky,
}

/// <summary>
/// Material record (D21). From glTF: palette row 0, coefficient a = 0, t = 0, average color = linear average of the base
/// color texture x baseColorFactor, emissive (unlit) from an untextured emissive factor. A scene's .materials file
/// (<see cref="MaterialsFile"/>) overrides row, secondary row, t, a, emissive and average color.
/// Texture fields index <see cref="Scene.Textures"/>; -1 = none (a 1x1 default is bound).
/// </summary>
public sealed record Material(string Name, uint PaletteRow, float CoeffA, Vector3 AverageColor, bool Emissive)
{
    /// <summary>Name of the engine's fallback material for meshes without one (not part of any .materials file).</summary>
    public const string EngineDefaultName = "default";

    /// <summary>D21 t: how much texture color detail (relative to <see cref="AverageColor"/>) is kept; 0 = pure palette.</summary>
    public float T { get; init; }

    /// <summary>D35 shading model; <see cref="ShadingModel.Lit"/> ignores <see cref="PaletteRow"/>, a and t.</summary>
    public ShadingModel Shading { get; init; }

    /// <summary>Linear color of an emissive surface (.materials emissive_color); null = base color x texture.</summary>
    public Vector3? EmissiveColor { get; init; }

    /// <summary>D24 kind of an emissive material; only <see cref="EmissiveKind.Sky"/> stays unfogged (D35).</summary>
    public EmissiveKind EmissiveKind { get; init; }

    /// <summary>D21 secondary palette row (moss, rust, dust) and its weight 0..1.</summary>
    public uint SecondaryRow { get; init; }

    public float SecondaryWeight { get; init; }

    /// <summary>D23 wet surface 0..1 (.materials wetness): darker 受光位置 plus a main light sheen (wetness.wgsl).</summary>
    public float Wetness { get; init; }

    /// <summary>
    /// Rain wetness speed exponent (.materials rain_dry, default 1; docs/雨淋潮湿.md 第 5 节): above 1 dries faster (metal,
    /// glass), below 1 slower (wood, soil).
    /// </summary>
    public float RainDry { get; init; } = 1f;

    /// <summary>Groups of pen strokes, more of them in the dark (.materials hatch, hatch.wgsl); they follow the texture coordinates.</summary>
    public bool Hatch { get; init; }

    /// <summary>The pen strokes follow the u axis of the texture instead of v (.materials hatch_along = u), for trim sheets.</summary>
    public bool HatchAlongU { get; init; }

    /// <summary>Whose outline.* values draw its contour lines (.materials outline); <see cref="Foliage"/> materials always take those of plants.</summary>
    public OutlineGroup Outline { get; init; }

    /// <summary>D33 highlight strength of a lit material (.materials specular, specular.wgsl); 0 = none.</summary>
    public float Specular { get; init; }

    /// <summary>D33 roughness 0.1..1 (.materials roughness): small = small sharp highlight.</summary>
    public float Roughness { get; init; } = 0.4f;

    /// <summary>Painted band highlight of rough metal on a lit material (.materials brush_light, brush_light.wgsl); 0 = none.</summary>
    public float BrushLight { get; init; }

    /// <summary>Light through thin things: leaves, petals, cloth, paper (.materials and .dressing transmission, transmission.wgsl); 0 = none.</summary>
    public float Transmission { get; init; }

    /// <summary>Palette row that colors the light that came through; <see cref="GpuMaterial.NoRow"/> = the color of the lit side.</summary>
    public uint TransmissionRow { get; init; } = GpuMaterial.NoRow;

    /// <summary>Thickest body the light gets through (m).</summary>
    public float TransmissionDepth { get; init; } = MaterialEntry.DefaultTransmissionDepth;

    /// <summary>True for the fallback created by <see cref="Scene.DefaultMaterialIndex"/>.</summary>
    public bool IsEngineDefault { get; init; }

    public int BaseColorTexture { get; init; } = -1;

    public int NormalTexture { get; init; } = -1;

    public int OcclusionTexture { get; init; } = -1;

    /// <summary>
    /// Loaded but not used: the D21 G-buffer has no roughness/metalness channel. Equal to <see cref="OcclusionTexture"/>
    /// for packed ORM images (AO is read from R either way).
    /// </summary>
    public int MetallicRoughnessTexture { get; init; } = -1;

    public float NormalScale { get; init; } = 1f;

    public float OcclusionStrength { get; init; } = 1f;

    /// <summary>D22 小尺度 AO 强度 (.materials ao_small): multiplies ao.strength for this material; 1 = full, 0 = none.</summary>
    public float SmallAoStrength { get; init; } = 1f;

    /// <summary>False for materials without surface data (Blender volume materials export as a bare name).</summary>
    public bool CastsShadows { get; init; } = true;

    /// <summary>
    /// glTF doubleSided (Blender: material setting Backface Culling off): both sides are drawn and shaded, also by the probe
    /// bake. Without it the geometry pass leaves out back faces (cull.backfaces), so the mesh has to be closed.
    /// </summary>
    public bool DoubleSided { get; init; }

    /// <summary>
    /// Dressing foliage card (<see cref="DressingFile"/>): alpha-tested against <see cref="AlphaCutoff"/>, base color
    /// texture R = luminance and G = secondary row mask, vertex color = wind weight / phase / luminance x 0.5, wrap
    /// lighting. Not part of the probe bake.
    /// </summary>
    public bool Foliage { get; init; }

    public float AlphaCutoff { get; init; } = 0.5f;

    /// <summary>Foliage wrap lighting (0 = plain N·L).</summary>
    public float Wrap { get; init; }

    /// <summary>Foliage wind multiplier.</summary>
    public float Wind { get; init; }

    /// <summary>Layer 2 material mask amounts 0..1: x moss, y streak, z dust, w crevice grime (<see cref="Weathering"/>; 0 = none).</summary>
    public Vector4 Weather { get; init; }
}

/// <summary>
/// Projected box decal (<see cref="DressingFile"/>): the unit cube (-0.5..0.5) placed by <see cref="World"/>, local +Z =
/// surface normal (projection axis), local +Y = tile up. Writes gbuffer.decal channel weights = <see cref="Weights"/> x
/// atlas R + <see cref="CoreWeights"/> x atlas G, faded by the angle to the surface normal and toward the box ends.
/// <see cref="Gate"/> = moisture gate lo..hi of its group, (0, 0) = none (<see cref="MoistureData.ApplyGates"/>).
/// </summary>
public readonly record struct Decal(string Name, Matrix4x4 World, Vector4 Rect, Vector4 Weights, Vector4 CoreWeights, Vector2 Gate = default);

/// <summary>A camera from the source file.</summary>
public readonly record struct NamedCamera(string Name, CameraPose Pose);

/// <summary>Camera placement: position plus yaw/pitch in radians (see <see cref="MathUtil.ForwardFromYawPitch"/>).</summary>
public readonly record struct CameraPose(Vector3 Position, float Yaw, float Pitch);

public sealed class Scene
{
    public const int MaxLights = 64;

    private CameraPose? _camera;

    public Scene(string name)
    {
        Name = name;
        SourceHash = SHA256.HashData(Encoding.UTF8.GetBytes("builtin:" + name));
    }

    public string Name { get; }

    /// <summary>Full path of the file the scene was loaded from; null for built-in scenes (keys the probe bake cache).</summary>
    public string? SourcePath { get; set; }

    /// <summary>The scene text it was built from (<see cref="SceneLoader"/>); null for built-in scenes and bare glTF files.</summary>
    public ComposedScene? Source { get; init; }

    /// <summary>Folder that asset paths in <see cref="Source"/> are relative to.</summary>
    public string AssetRoot { get; init; } = "";

    /// <summary>Full path of an asset named in a component.</summary>
    public string ResolveAsset(string path)
    {
        var fullPath = Path.GetFullPath(Path.Combine(AssetRoot, path));
        return File.Exists(fullPath) ? fullPath : throw new FileNotFoundException($"asset '{path}' of scene '{Name}' not found ({fullPath})");
    }

    /// <summary>
    /// SHA-256 of the scene's source content, computed once at load time (keys the probe bake cache): the glTF file with
    /// its external buffers and images (<see cref="GltfLoader"/>), the maps, placement and lights of scene text
    /// (<see cref="SceneLoader"/>), then every applied .materials file
    /// (<see cref="AppendSource"/>). Built-in scenes hash a fixed string with their name.
    /// </summary>
    public byte[] SourceHash { get; set; }

    /// <summary>Chains <paramref name="bytes"/> into <see cref="SourceHash"/>: SHA-256(SourceHash ‖ bytes).</summary>
    public void AppendSource(ReadOnlySpan<byte> bytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(SourceHash);
        hash.AppendData(bytes);
        SourceHash = hash.GetHashAndReset();
    }

    public List<Mesh> Meshes { get; } = [];

    public List<MeshInstance> Instances { get; } = [];

    /// <summary>Entity id of each instance a model or box component placed: the first <see cref="PlacedInstances"/> of <see cref="Instances"/>.</summary>
    public List<string> InstanceOwners { get; } = [];

    /// <summary>Instances placed by model and box components; what the field and the host add comes after them.</summary>
    public int PlacedInstances => InstanceOwners.Count;

    internal int PlacedMeshes { get; set; }

    internal int PlacedMaterials { get; set; }

    internal int PlacedTextures { get; set; }

    /// <summary>Instances of the field (<see cref="FieldScene"/>) right after the placed ones.</summary>
    internal int FieldInstances { get; set; }

    internal int FixedMeshes { get; private set; }

    internal int FixedMaterials { get; private set; }

    internal int FixedTextures { get; private set; }

    /// <summary>What was added since the placed ones belongs to the scene and is built once (field, dressing); what comes later is the host's and is added again after every edit.</summary>
    internal void NoteFixed()
    {
        FixedMeshes = Meshes.Count - PlacedMeshes;
        FixedMaterials = Materials.Count - PlacedMaterials;
        FixedTextures = Textures.Count - PlacedTextures;
    }

    /// <summary>Room for more instances and materials than the scene has now, so <c>Renderer.ReplaceScene</c> can grow it (editor).</summary>
    public bool HasHeadroom { get; set; }

    /// <summary>GPU-driven instances (S5): dressing foliage cards, drawn by the instanced passes (not part of <see cref="Instances"/>).</summary>
    public List<GpuDrawInstance> DrawInstances { get; } = [];

    /// <summary>World bounds of the <see cref="DrawInstances"/> geometry before wind; part of <see cref="ComputeBounds"/> without a filter.</summary>
    public (Vector3 Min, Vector3 Max)? DrawInstanceBounds { get; set; }

    /// <summary>Heightfield of a field scene (<see cref="FieldScene"/>), or null.</summary>
    public FieldGrid? Field { get; set; }

    /// <summary>GPU grass of a field scene (S5), or null.</summary>
    public GrassField? Grass { get; set; }

    /// <summary>Interactive shallow-water patch of a field scene (S5), or null.</summary>
    public WaterPatch? Water { get; set; }

    /// <summary>Scripted presentation movers (S5): disturb grass and water when no host sets movers.</summary>
    public List<ScriptedMover> Movers { get; } = [];

    public List<Light> Lights { get; } = [];

    public List<Material> Materials { get; } = [];

    /// <summary>
    /// For the first materials (<see cref="PlacedMaterials"/>): the scene file they were placed by, whose .materials file
    /// describes them; null for the engine's own. In a world the same model may look different in another region's file.
    /// </summary>
    public List<string?> MaterialFiles { get; } = [];

    public List<TextureImage> Textures { get; } = [];

    /// <summary>Dressing decals (<see cref="DressingFile"/>), drawn by the decal pass into gbuffer.decal.</summary>
    public List<Decal> Decals { get; } = [];

    /// <summary>Decal atlas (linear RGBA: R intensity mask, G core mask); null = no decals.</summary>
    public TextureImage? DecalAtlas { get; set; }

    /// <summary>Layer 2 material mask parameters (<see cref="Weathering"/>, reads <see cref="Moisture"/>); null = off.</summary>
    public WeatheringData? Weathering { get; set; }

    /// <summary>Baked moisture field (moisture.* keys, derived data), shared by the material mask, the surface wetness and the dressing density; null = none.</summary>
    public MoistureData? Moisture { get; set; }

    /// <summary>Placement of the moisture field of a streamed world, whose tiles <see cref="Streamed"/> brings; null = no field, or a whole scene (<see cref="Moisture"/>).</summary>
    public MoistureWindow? MoistureWindow { get; set; }

    /// <summary>Room for the dressing of a streamed world, which <see cref="Streamed"/> fills; null = none, or a whole scene (<see cref="DrawInstances"/>, <see cref="Decals"/>).</summary>
    public DressingRoom? DressingRoom { get; set; }

    /// <summary>Placement of the probes of a streamed world, whose tiles <see cref="Streamed"/> brings; null = none, or a whole scene, which the renderer bakes itself.</summary>
    public ProbeWindow? ProbeWindow { get; set; }

    /// <summary>Where the light of <see cref="ProbeWindow"/> follows lights that are not as baked (probe.realtime = 1); null = nowhere.</summary>
    public GiWindow? GiWindow { get; set; }

    /// <summary>Gated foliage entries of the dressing, in instance order, until <see cref="MoistureData.ApplyGates"/> consumes them.</summary>
    public List<FoliageGate> FoliageGates { get; } = [];

    /// <summary>D23 particle types, emitters, wind volumes and colliders (<see cref="ParticleScene"/>); null = none.</summary>
    public ParticleScene? Particles { get; set; }

    /// <summary>Rain map of the scene (docs/雨淋潮湿.md 第 4 节, derived data); null = no rain wetness.</summary>
    public RainMap? Rain { get; set; }

    /// <summary>Placement of the rain map of a streamed world, whose tiles <see cref="Streamed"/> brings; null = no rain wetness, or a whole scene (<see cref="Rain"/>).</summary>
    public RainWindow? RainWindow { get; set; }

    /// <summary>
    /// Parts of a streamed world that come and go while the renderer runs, drawn besides <see cref="Instances"/>; null for an
    /// ordinary scene. Their materials are in <see cref="Materials"/> from the start. No probes are baked for such a scene.
    /// </summary>
    public IStreamedScene? Streamed { get; set; }

    /// <summary>D21/D22 region palette, louver open state (palette texture layer 0).</summary>
    public Palette PaletteOpen { get; set; } = Palette.Default;

    /// <summary>Louver closed state (layer 1), blended by 1 - louver.openness.</summary>
    public Palette PaletteClosed { get; set; } = Palette.Default;

    /// <summary>Palettes the regions show instead of <see cref="PaletteOpen"/> and <see cref="PaletteClosed"/>; same rows, so row numbers hold for all.</summary>
    public RegionPalettes RegionPalettes { get; set; } = RegionPalettes.None;

    /// <summary>Cameras from the source file in file order.</summary>
    public List<NamedCamera> Cameras { get; } = [];

    /// <summary>Default camera: set explicitly, else the first file camera, else null (automatic view).</summary>
    public CameraPose? Camera
    {
        get
        {
            if (_camera != null)
                return _camera;
            if (Cameras.Count > 0)
                return Cameras[0].Pose;
            return null;
        }
        set => _camera = value;
    }

    /// <summary>Finds a file camera by index or name (case-insensitive).</summary>
    public bool TryFindCamera(string indexOrName, out NamedCamera camera)
    {
        camera = default;
        if (int.TryParse(indexOrName, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var index))
        {
            if (index < 0 || index >= Cameras.Count)
                return false;
            camera = Cameras[index];
            return true;
        }
        foreach (var candidate in Cameras)
        {
            if (!string.Equals(candidate.Name, indexOrName, StringComparison.OrdinalIgnoreCase))
                continue;
            camera = candidate;
            return true;
        }
        return false;
    }

    /// <summary>Default light added when a scene has none.</summary>
    public static Light DefaultLight => new(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(-0.4f, -1f, -0.3f)), Vector3.One, 3f, 0f, 0f, 0f);

    /// <summary>Adds <see cref="DefaultLight"/> when the scene has no lights; logs a note.</summary>
    public void EnsureLight(TextWriter log)
    {
        if (Lights.Count > 0)
            return;
        Lights.Add(DefaultLight);
        log.WriteLine($"scene '{Name}' has no lights: added default directional light (-0.4,-1,-0.3), intensity 3");
    }

    /// <summary>Ensures material index 0 exists (white, non-emissive) for meshes without a material.</summary>
    public int DefaultMaterialIndex()
    {
        for (var i = 0; i < Materials.Count; i++)
        {
            if (Materials[i].IsEngineDefault)
                return i;
        }
        Materials.Add(new Material(Material.EngineDefaultName, 0, 0f, Vector3.One, false) { IsEngineDefault = true });
        return Materials.Count - 1;
    }

    /// <summary>
    /// World-space bounds of the whole world of <see cref="Streamed"/>, else of all instances plus <see cref="DrawInstanceBounds"/>, or of the mesh instances
    /// <paramref name="include"/> accepts; (0, 0) when none.
    /// </summary>
    public (Vector3 Min, Vector3 Max) ComputeBounds(Func<MeshInstance, bool>? include = null)
    {
        if (Streamed != null && include == null)
            return Streamed.Bounds;
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var any = false;
        foreach (var instance in Instances)
        {
            if (include != null && !include(instance))
                continue;
            any = true;
            var mesh = Meshes[instance.MeshIndex];
            for (var corner = 0; corner < 8; corner++)
            {
                var local = new Vector3((corner & 1) == 0 ? mesh.BoundsMin.X : mesh.BoundsMax.X, (corner & 2) == 0 ? mesh.BoundsMin.Y : mesh.BoundsMax.Y, (corner & 4) == 0 ? mesh.BoundsMin.Z : mesh.BoundsMax.Z);
                var world = Vector3.Transform(local, instance.World);
                min = Vector3.Min(min, world);
                max = Vector3.Max(max, world);
            }
        }
        if (include == null && DrawInstanceBounds is { } drawBounds)
        {
            any = true;
            min = Vector3.Min(min, drawBounds.Min);
            max = Vector3.Max(max, drawBounds.Max);
        }
        if (!any)
            return (Vector3.Zero, Vector3.Zero);
        return (min, max);
    }

    /// <summary>
    /// File camera if present, otherwise an automatic view: from the bounds center back along (+1,+0.6,+1)
    /// to twice the bounding-sphere radius, looking at the center.
    /// </summary>
    public CameraPose DefaultCamera()
    {
        if (Camera is { } pose)
            return pose;
        var (min, max) = ComputeBounds();
        var center = (min + max) * 0.5f;
        var radius = MathF.Max((max - min).Length() * 0.5f, 0.01f);
        var back = Vector3.Normalize(new Vector3(1f, 0.6f, 1f));
        var position = center + back * (radius * 2f);
        var (yaw, pitch) = MathUtil.YawPitchFromForward(center - position);
        return new CameraPose(position, yaw, pitch);
    }
}
