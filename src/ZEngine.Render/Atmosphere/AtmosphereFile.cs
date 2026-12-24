using System.Globalization;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>The numbers of an atmosphere profile, in the order of <see cref="AtmosphereFile.Fields"/>.</summary>
public enum AtmosphereField
{
    SkyIntensity,
    SkyFog,
    SkyFogBias,
    SunIntensity,
    SunAngle,
    ProbeSkyIntensity,
    FogDensity,
    FogHeightDensity,
    FogHeightBase,
    FogHeightFalloff,
    FogMax,
    FogAlbedo,
    FogInscatterScale,
    FogAmbientScale,
    FogPaletteScale,
    FogPhaseForward,
    FogPhaseBack,
    FogPhaseMix,
    BloomThreshold,
    BloomKnee,
    BloomIntensity,
    BloomEmissiveGain,
    Vignette,
    Dither,
}

/// <summary>A number of a profile: its key, its limits and the value where no profile sets it (that of the .params).</summary>
public sealed record AtmosphereNumber(AtmosphereField Field, string Key, float Min, float Max, Func<RenderSettings, float> Base);

/// <summary>
/// The look of one weather (D24): what its file sets; everything else is that of the .params.
/// </summary>
/// <param name="Weather">File name without extension: <see cref="AtmosphereSet.Clear"/> or a weather of the simulation.</param>
/// <param name="Values">By <see cref="AtmosphereField"/>; null = not in the file.</param>
/// <param name="SkyRow">Palette row of sky surfaces; null or <see cref="MaterialEntry.NoRow"/> = the color of their material.</param>
/// <param name="AmbientRow">Palette row that colors the indirect light of lit materials; null = ambient.row of the .params.</param>
public sealed record AtmosphereProfile(string Weather, IReadOnlyList<float?> Values, string? SkyRow, string? AmbientRow);

/// <summary>
/// Reads <c>&lt;weather&gt;.atmos</c> (docs/预研规划.md D24), one profile per weather. All keys are optional; an unknown key,
/// a value that is no number or outside its limits is an error.
/// <code>
/// sky.row = far              palette row of emissive surfaces of kind sky, looked up at the lightness of their own color
///                            (none = keep the color of the material)
/// sky.intensity = 1          factor of their brightness, also in the bloom
/// sky.fog = 0                share of the fog they get: 0 = none, 1 = like any surface
/// sky.fog_bias = 0           more fog behind the panel, in multiples of the fog in front of it
/// sun.intensity = 1          factor of the main light, on surfaces and in the fog
/// sun.angle_deg = 1          instead of light.sun_angle_deg: larger = softer shadows
/// ambient.row = none         instead of ambient.row
/// probe.sky_intensity = 1    factor of probe.sky_radiance, without a new bake; of light.ambient in a scene without probes,
///                            of the brightness of a grass sheet, and of the lights with light.follow_sky
/// fog.*, bloom.*, post.*     instead of the same key: fog.density, height_density, height_base, height_falloff, max,
///                            albedo, inscatter_scale, ambient_scale, palette_scale, phase_forward, phase_back, phase_mix;
///                            bloom.threshold, knee, intensity, emissive_gain; post.vignette, dither
/// </code>
/// Switches and sizes (fog.enabled, froxel.*, bloom.enabled, bloom.mips) stay in the .params.
/// </summary>
public static class AtmosphereFile
{
    public const string Extension = ".atmos";

    private const string SkyRowKey = "sky.row";
    private const string AmbientRowKey = "ambient.row";

    public static IReadOnlyList<AtmosphereNumber> Fields { get; } =
    [
        new(AtmosphereField.SkyIntensity, "sky.intensity", 0f, float.MaxValue, _ => 1f),
        new(AtmosphereField.SkyFog, "sky.fog", 0f, 1f, _ => 0f),
        new(AtmosphereField.SkyFogBias, "sky.fog_bias", 0f, 100f, _ => 0f),
        new(AtmosphereField.SunIntensity, "sun.intensity", 0f, float.MaxValue, _ => 1f),
        new(AtmosphereField.SunAngle, "sun.angle_deg", 0f, 20f, settings => settings.SunAngleDegrees),
        new(AtmosphereField.ProbeSkyIntensity, "probe.sky_intensity", 0f, float.MaxValue, _ => 1f),
        new(AtmosphereField.FogDensity, "fog.density", 0f, float.MaxValue, settings => settings.FogDensity),
        new(AtmosphereField.FogHeightDensity, "fog.height_density", 0f, float.MaxValue, settings => settings.FogHeightDensity),
        new(AtmosphereField.FogHeightBase, "fog.height_base", float.MinValue, float.MaxValue, settings => settings.FogHeightBase),
        new(AtmosphereField.FogHeightFalloff, "fog.height_falloff", 0f, float.MaxValue, settings => settings.FogHeightFalloff),
        new(AtmosphereField.FogMax, "fog.max", 0f, 1f, settings => settings.FogMax),
        new(AtmosphereField.FogAlbedo, "fog.albedo", 0f, 1f, settings => settings.FogAlbedo),
        new(AtmosphereField.FogInscatterScale, "fog.inscatter_scale", 0f, float.MaxValue, settings => settings.FogInscatterScale),
        new(AtmosphereField.FogAmbientScale, "fog.ambient_scale", 0f, float.MaxValue, settings => settings.FogAmbientScale),
        new(AtmosphereField.FogPaletteScale, "fog.palette_scale", 0f, float.MaxValue, settings => settings.FogPaletteScale),
        new(AtmosphereField.FogPhaseForward, "fog.phase_forward", -0.95f, 0.95f, settings => settings.FogPhaseForward),
        new(AtmosphereField.FogPhaseBack, "fog.phase_back", -0.95f, 0.95f, settings => settings.FogPhaseBack),
        new(AtmosphereField.FogPhaseMix, "fog.phase_mix", 0f, 1f, settings => settings.FogPhaseMix),
        new(AtmosphereField.BloomThreshold, "bloom.threshold", 0f, float.MaxValue, settings => settings.BloomThreshold),
        new(AtmosphereField.BloomKnee, "bloom.knee", 0f, 1f, settings => settings.BloomKnee),
        new(AtmosphereField.BloomIntensity, "bloom.intensity", 0f, float.MaxValue, settings => settings.BloomIntensity),
        new(AtmosphereField.BloomEmissiveGain, "bloom.emissive_gain", 0f, float.MaxValue, settings => settings.BloomEmissiveGain),
        new(AtmosphereField.Vignette, "post.vignette", 0f, 1f, settings => settings.PostVignette),
        new(AtmosphereField.Dither, "post.dither", 0f, 4f, settings => settings.PostDither),
    ];

    public static AtmosphereProfile Load(string path) => Parse(File.ReadAllText(path), Path.GetFileNameWithoutExtension(path), path);

    /// <summary>Throws <see cref="FormatException"/> naming <paramref name="source"/> and the key.</summary>
    public static AtmosphereProfile Parse(string text, string weather, string source)
    {
        if (!ParamFile.TryParse(text, out var file, out var error))
            throw new FormatException($"{source}: {error}");
        var values = new float?[Fields.Count];
        string? skyRow = null;
        string? ambientRow = null;
        foreach (var key in file.Keys)
        {
            file.TryGetString(key, out var value);
            if (key == SkyRowKey)
            {
                skyRow = value;
                continue;
            }
            if (key == AmbientRowKey)
            {
                ambientRow = value;
                continue;
            }
            var field = Fields.FirstOrDefault(field => field.Key == key) ?? throw new FormatException($"{source}: line {file.LineOf(key)}: '{key}' is not a key of an atmosphere profile");
            if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !(number >= field.Min && number <= field.Max))
                throw new FormatException($"{source}: line {file.LineOf(key)}: '{key} = {value}' is not a number{Limits(field)}");
            values[(int)field.Field] = number;
        }
        return new AtmosphereProfile(weather, values, skyRow, ambientRow);
    }

    private static string Limits(AtmosphereNumber field)
    {
        var text = "";
        if (field.Min != float.MinValue)
            text += FormattableString.Invariant($" from {field.Min}");
        if (field.Max != float.MaxValue)
            text += FormattableString.Invariant($" to {field.Max}");
        return text;
    }
}
