using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>What the grass sheet shows instead of its colors (<c>sheet.debug</c>).</summary>
public enum GrassSheetDebug
{
    None,
    /// <summary>Height of the sheet with the terrain, black = ground.</summary>
    Height,
    /// <summary>Lean with the wind: red downwind, blue swung back upwind.</summary>
    Lean,
    /// <summary>Place on the color ramps before the sun.</summary>
    Tone,
    /// <summary>Sun left after clouds, relief and the scene's objects.</summary>
    Shadow,
    /// <summary>Level of the flat color patches.</summary>
    Patch,
    /// <summary>Thickness of grass toward the sun.</summary>
    Path,
    /// <summary>Which draw a pixel comes from: red near blades, blue far blades, yellow gold blades, dark floor, brown ground.</summary>
    Kind,
    /// <summary>Lights besides the main one: red on the side the camera sees, green through the blades.</summary>
    Lights,
}

/// <summary>One step of a color ramp: linear color and relative width.</summary>
public readonly record struct GrassSheetStep(Vector3 Color, float Width);

/// <summary>A stretch of a palette row, <see cref="From"/> .. <see cref="To"/> on its 0..1; <see cref="Name"/> empty = none.</summary>
public readonly record struct GrassSheetRow(string Name, float From, float To)
{
    public static GrassSheetRow None => new("", 0f, 1f);
}

/// <summary>
/// The look of the scene's grass sheet (docs/草浪.md), the sheet.* keys of the scene .params; hot reload. Only used by a
/// scene with a <see cref="GrassSheetComponent"/>. Besides one key per number of <see cref="GrassSheetParams"/>:
/// <code>
/// sheet.enabled = 1
/// sheet.msaa = 1|4                samples per pixel of the grass (4 = MSAA 4x)
/// sheet.radius = 40               the field that carries height, wind and shadows reaches this far (m)
/// sheet.resolution = 1024         its texels per side
/// sheet.lit.N = r g b width       sunlit color ramp, N = 0, 1, ... without gaps, sRGB 0..1, from dark to light
/// sheet.shadow.N = r g b width    shadow color ramp
/// sheet.lit_row = none|name [from to]  takes the sunlit ramp from this row of the open palette instead, from its
///                                 position from (dark end) to to (default 0 1)
/// sheet.shadow_row = none|name [from to]   the same for the shadow ramp
/// sheet.sunlit_row = none|name [from to]   sheet.sunlit is the color at to
/// sheet.hardness = 0.2            0 = the ramp steps flow into each other, 1 = hard borders
/// sheet.sunlit = r g b            sRGB: what the sun turns the grass into
/// sheet.gold = r g b              linear, above 1 blooms: the gold blades
/// sheet.wind_direction = x z      world direction the wind blows to
/// sheet.cloud_speed = 0.6         m/s, along the wind
/// sheet.gust_count, gust_width, gust_lifetime, gust_spread_deg, gust_thickness, gust_thickness_variation
///                                 the pressed arcs that cross the field
/// sheet.rain = 0                  0..1: how far the weather (rain.*) changes the grass, 0 = not at all. In full rain:
/// sheet.rain_cloud_coverage, rain_cloud_strength     what cloud_coverage and cloud_strength become
/// sheet.rain_tone, rain_sheen     wet grass: tone lost, sky mirrored by leaning blades. Gold blades go out.
/// sheet.sky_horizon, sky_zenith, sky_ground = r g b (linear), sky_falloff, sky_sun_deg
///                                 the sky behind the grass; sky_falloff = how fast it turns from the horizon to the
///                                 zenith color, sky_sun_deg = angular radius of the sun disc, 0 = none
/// sheet.debug = none|height|lean|tone|shadow|patch|path|kind|lights
/// </code>
/// </summary>
public sealed class GrassSheetSettings
{
    public const string Prefix = "sheet.";
    public const int MaxGusts = 24;
    private const int MaxSteps = 16;

    private GrassSheetParams _params = new();

    public bool Enabled { get; set; } = true;

    /// <summary>Samples per pixel, 1 or 4 (the only counts WebGPU guarantees).</summary>
    public int Msaa { get; set; } = 4;

    public float Radius { get; set; } = 40f;
    public int Resolution { get; set; } = 1024;
    public GrassSheetStep[] Lit { get; set; } = [Step(0.0013794977f, 0.2924528f, 0.083175704f, 0.5f), Step(0.29803923f, 0.48235294f, 0.09411765f, 1f), Step(0.44313726f, 0.627451f, 0.20392157f, 1f), Step(0.5372549f, 0.72156864f, 0.30588236f, 0.5f)];
    public GrassSheetStep[] Shadow { get; set; } = [Step(0.05490196f, 0.27450982f, 0.23529412f, 0.5f), Step(0.09411765f, 0.4117647f, 0.29803923f, 1f), Step(0.20784314f, 0.5254902f, 0.30588236f, 0.5f)];
    public float Hardness { get; set; } = 0.2f;
    public Vector3 Sunlit { get; set; } = Linear(new Vector3(0.7920701f, 1f, 0.25943398f));
    public Vector3 Gold { get; set; } = new(1.2875378f, 2.3461432f, 0f);
    public Vector2 WindDirection { get; set; } = Vector2.Normalize(new Vector2(1f, -0.35f));
    public float CloudSpeed { get; set; } = 0.6f;
    public int GustCount { get; set; } = 4;
    public float GustWidth { get; set; } = 13f;
    public float GustLifetime { get; set; } = 8.69f;
    public float GustSpreadDegrees { get; set; }
    public float GustThickness { get; set; } = 6f;
    public float GustThicknessVariation { get; set; } = 0.7f;
    public GrassSheetRow LitRow { get; set; } = GrassSheetRow.None;
    public GrassSheetRow ShadowRow { get; set; } = GrassSheetRow.None;
    public GrassSheetRow SunlitRow { get; set; } = GrassSheetRow.None;
    public float Rain { get; set; }
    public float RainCloudCoverage { get; set; } = 1f;
    public float RainCloudStrength { get; set; } = 0.95f;
    public float RainTone { get; set; } = 0.12f;
    public float RainSheen { get; set; } = 0.25f;
    public Vector3 SkyHorizon { get; set; } = new(0.85f, 1.05f, 1.1f);
    public Vector3 SkyZenith { get; set; } = new(0.1f, 0.19f, 0.42f);
    public Vector3 SkyGround { get; set; } = new(0.35f, 0.45f, 0.4f);
    public float SkyFalloff { get; set; } = 3.8f;
    public float SkySunDegrees { get; set; } = 2f;
    public GrassSheetDebug Debug { get; set; }

    /// <summary>The numbers as the shaders get them; derived ones filled in.</summary>
    public GrassSheetParams Params
    {
        get
        {
            var result = _params;
            result.BladeRadius = MathF.Min(result.BladeRadius, Radius - 1f);
            result.BladeFullRadius = MathF.Min(result.BladeFullRadius, result.BladeRadius);
            result.PatchLevels = Lit.Length;
            result.WindX = WindDirection.X;
            result.WindZ = -WindDirection.Y;
            return result;
        }
    }

    public void Apply(ParamFile file, TextWriter? log)
    {
        for (var i = 0; i < GrassSheetParams.All.Length; i++)
        {
            var param = GrassSheetParams.All[i];
            if (!param.Derived)
                _params[i] = Number(file, param.Name, _params[i], param.Min, param.Max);
        }
        Enabled = Number(file, "enabled", Enabled ? 1f : 0f, 0f, 1f) >= 0.5f;
        Msaa = Number(file, "msaa", Msaa, 1f, 4f) >= 2f ? 4 : 1;
        Radius = Number(file, "radius", Radius, 6f, 100f);
        Resolution = (int)Number(file, "resolution", Resolution, 256f, 2048f);
        Lit = Ramp(file, "lit", Lit, log);
        Shadow = Ramp(file, "shadow", Shadow, log);
        Hardness = Number(file, "hardness", Hardness, 0f, 1f);
        Sunlit = SrgbColor(file, "sunlit", Sunlit);
        Gold = Color(file, "gold", Gold);
        WindDirection = Direction(file, WindDirection, log);
        CloudSpeed = Number(file, "cloud_speed", CloudSpeed, 0f, 5f);
        GustCount = (int)Number(file, "gust_count", GustCount, 0f, MaxGusts);
        GustWidth = Number(file, "gust_width", GustWidth, 1f, 30f);
        GustLifetime = Number(file, "gust_lifetime", GustLifetime, 1f, 30f);
        GustSpreadDegrees = Number(file, "gust_spread_deg", GustSpreadDegrees, 0f, 45f);
        GustThickness = Number(file, "gust_thickness", GustThickness, 0.5f, 20f);
        GustThicknessVariation = Number(file, "gust_thickness_variation", GustThicknessVariation, 0f, 0.95f);
        LitRow = Row(file, "lit_row", LitRow, log);
        ShadowRow = Row(file, "shadow_row", ShadowRow, log);
        SunlitRow = Row(file, "sunlit_row", SunlitRow, log);
        Rain = Number(file, "rain", Rain, 0f, 1f);
        RainCloudCoverage = Number(file, "rain_cloud_coverage", RainCloudCoverage, 0f, 1f);
        RainCloudStrength = Number(file, "rain_cloud_strength", RainCloudStrength, 0f, 1f);
        RainTone = Number(file, "rain_tone", RainTone, 0f, 1f);
        RainSheen = Number(file, "rain_sheen", RainSheen, 0f, 2f);
        SkyHorizon = Color(file, "sky_horizon", SkyHorizon);
        SkyZenith = Color(file, "sky_zenith", SkyZenith);
        SkyGround = Color(file, "sky_ground", SkyGround);
        SkyFalloff = Number(file, "sky_falloff", SkyFalloff, 0f, 100f);
        SkySunDegrees = Number(file, "sky_sun_deg", SkySunDegrees, 0f, 20f);
        if (!file.TryGetString(Prefix + "debug", out var view))
            return;
        if (Enum.TryParse<GrassSheetDebug>(view, true, out var debug) && Enum.IsDefined(debug))
            Debug = debug;
        else
            log?.WriteLine($"params: {Prefix}debug '{view}' is not none|height|lean|tone|shadow|patch|path|kind|lights; keeping {Debug}");
    }

    private static GrassSheetStep Step(float r, float g, float b, float width) => new(Linear(new Vector3(r, g, b)), width);

    private static Vector3 Linear(Vector3 srgb) => ZEngine.Core.OkLab.SrgbToLinear(srgb);

    private static float Number(ParamFile file, string name, float fallback, float min, float max)
    {
        var value = file.GetFloat(Prefix + name, fallback);
        if (!float.IsFinite(value))
            return fallback;
        return Math.Clamp(value, min, max);
    }

    private static Vector3 Color(ParamFile file, string name, Vector3 fallback)
    {
        var value = file.GetVec3(Prefix + name, fallback);
        if (!float.IsFinite(value.X + value.Y + value.Z))
            return fallback;
        return Vector3.Max(value, Vector3.Zero);
    }

    private static Vector3 SrgbColor(ParamFile file, string name, Vector3 fallback)
    {
        if (!file.TryGetVec3(Prefix + name, out _))
            return fallback;
        return Linear(Color(file, name, Vector3.Zero));
    }

    private static Vector2 Direction(ParamFile file, Vector2 fallback, TextWriter? log)
    {
        if (!file.TryGetString(Prefix + "wind_direction", out var text))
            return fallback;
        Span<float> values = stackalloc float[2];
        if (TryNumbers(text, values) && values[0] * values[0] + values[1] * values[1] > 1e-6f)
            return Vector2.Normalize(new Vector2(values[0], values[1]));
        log?.WriteLine($"params: {Prefix}wind_direction '{text}' is not a direction 'x z'; keeping {fallback.X} {fallback.Y}");
        return fallback;
    }

    private static GrassSheetRow Row(ParamFile file, string name, GrassSheetRow fallback, TextWriter? log)
    {
        if (!file.TryGetString(Prefix + name, out var text))
            return fallback;
        if (text == "none")
            return GrassSheetRow.None;
        var split = text.IndexOf(' ');
        if (split < 0)
            return new GrassSheetRow(text, 0f, 1f);
        Span<float> range = stackalloc float[2];
        if (split > 0 && TryNumbers(text[split..], range))
            return new GrassSheetRow(text[..split], Math.Clamp(range[0], 0f, 1f), Math.Clamp(range[1], 0f, 1f));
        log?.WriteLine($"params: {Prefix}{name} '{text}' is not 'none', 'name' or 'name from to'; keeping {fallback}");
        return fallback;
    }

    private static GrassSheetStep[] Ramp(ParamFile file, string name, GrassSheetStep[] fallback, TextWriter? log)
    {
        var steps = new List<GrassSheetStep>();
        Span<float> values = stackalloc float[4];
        while (steps.Count < MaxSteps && file.TryGetString($"{Prefix}{name}.{steps.Count}", out var text))
        {
            if (!TryNumbers(text, values))
            {
                log?.WriteLine($"params: {Prefix}{name}.{steps.Count} '{text}' is not 'r g b width'; keeping the previous ramp");
                return fallback;
            }
            steps.Add(Step(MathF.Max(values[0], 0f), MathF.Max(values[1], 0f), MathF.Max(values[2], 0f), MathF.Max(values[3], 0.05f)));
        }
        if (steps.Count == 0)
            return fallback;
        return [.. steps];
    }

    private static bool TryNumbers(string text, Span<float> values)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != values.Length)
            return false;
        for (var i = 0; i < parts.Length; i++)
        {
            if (!float.TryParse(parts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out values[i]) || !float.IsFinite(values[i]))
                return false;
        }
        return true;
    }
}
