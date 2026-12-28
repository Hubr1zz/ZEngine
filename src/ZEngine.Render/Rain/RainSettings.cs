using System.Globalization;
using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>
/// Weather values the renderer shows (docs/雨淋潮湿.md 第 3 节): the simulation's <c>Weather</c> copied as plain numbers
/// (Render does not reference Simulation), or <c>rain.state</c> of the .params when no simulation runs.
/// </summary>
public readonly record struct RainState(float Rain, float Surface, float Puddle, float DrySeconds)
{
    public static RainState Dry => default;
}

/// <summary>
/// rain.storm: what heavy rain adds above <paramref name="Start"/> (docs/雨淋潮湿.md 第 13 节).
/// </summary>
/// <param name="Start">Rain at which it begins, full at rain 1; 1 = never.</param>
/// <param name="Drops">Falling drops at rain 1 as a multiple of rain.fall_rate.</param>
/// <param name="Smear">How far the picture is pulled along the rain.</param>
/// <param name="Haze">Density of the curtain of water per metre of open rain.</param>
/// <param name="Spray">Density of the spray over what the rain lands on.</param>
/// <param name="Darken">Share of the light taken away.</param>
public readonly record struct RainStorm(float Start, float Drops, float Smear, float Haze, float Spray, float Darken);

/// <summary>
/// Rain wetness tunables (docs/雨淋潮湿.md), the rain.* keys of the scene .params (missing keys keep the defaults). The
/// map keys (<c>rain.enabled</c>, <c>cell</c>, <c>tilt</c>, <c>puddle_radius</c>, <c>puddle_depth</c>, <c>puddle_slope</c>,
/// <c>drip_*</c>, <c>fall_*</c>, <c>storm_type</c>, <c>storm_water_*</c> and the first two numbers of <c>storm</c>) are read once when the scene loads (<see cref="RainMap"/>); the
/// others are shader uniforms and hot reload.
/// <code>
/// rain.enabled = 0|1                      0 (default) = no rain wetness at all
/// rain.state = rain surface puddle dry_s   weather shown without a simulation (headless, visual tests, non-play window)
/// rain.cell = 0.1                         rain map cell (m)
/// rain.tilt = dx dz                       horizontal drift per metre of fall
/// rain.wall = 0.35                        wetness share of vertical walls
/// rain.streaks = 0.6                      strength of the vertical run-off streaks on walls
/// rain.puddle_radius = 1.5                neighbourhood (m) of the lowness estimate
/// rain.puddle_depth = 0.04                lowness (m) that gives full puddle potential
/// rain.puddle_slope = 0.08                steepest height change per metre that still holds water
/// rain.puddle_flat = 0.35                 potential every flat open cell gets on top of its lowness
/// rain.puddle_noise = 0.6                 noise added to the potential (breaks puddles into patches)
/// rain.puddle_noise_scale = 1.2           noise cell (m)
/// rain.puddle_darken = 0.15               extra 受光位置 darkening under water
/// rain.ripples = light damp radius        ripples while it rains: how far they lighten and darken the ground (0 = only the
///                                         sheen of puddles), their strength on wet ground outside puddles, their radius
///                                         there (m, up to 0.1)
/// rain.drops = density radius             droplets per 0.1 m cell (0..1) and droplet radius (m)
/// rain.drop_slide = 0.05                  share of time a droplet on a wall slides down
/// rain.drip_drop = 0.5                    height step (m) that makes an eave (上面湿、下面空)
/// rain.drip_rate = 6                      drips per second per metre of eave at full wetness
/// rain.drip_type = drip                   particle type of the eave drips ("" = none)
/// rain.fall_type =                        particle type of the falling rain ("" = none)
/// rain.fall_rate = 3000                   falling drops per second at full rain, over the whole scene; in a streamed
///                                         world and with fall_follow in two boxes of 32 x 32 m, around the camera and ahead of it
/// rain.fall_follow = 0|1                  0 (default) = rain falls over what the rain map covers, 1 = around the camera; a world rains around the camera and refuses 0
/// rain.water = 1                          strength of the rings of rain on water (0 = none)
/// rain.storm = start drops smear haze spray darken   heavy rain above rain = start, full at 1 (<see cref="RainStorm"/>;
///                                         default 1 5 1.2 0.03 1 0.25 = never): up to drops x fall_rate falling drops, the
///                                         picture smeared along the rain, a curtain of water, spray, darkening
/// rain.storm_color = 0.2 0.215 0.24       color of the storm's curtain and spray by day (linear), times the light of the sky
/// rain.storm_type =                       particle type of the drops a storm adds ("" = rain.fall_type)
/// rain.storm_water_type =                 particle type of the drops that only show where they strike the water in a storm:
///                                         denser than the falling ones, for the splashes of its hit list ("" = none)
/// rain.storm_water_rate = 60              how many of them per second and m2 at rain 1
/// rain.splash_ground = count size         droplets of the falling rain on the ground: how many (0..2) and how large (0.25..3), as
///                                         multiples of what the particle types say (default 1 1)
/// rain.splash_water = count size          the same on water, with those of storm_water_type (default 1 1)
/// rain.moisture_wet = strength lo hi      standing dampness from the moisture field (moisture.* keys): surface wetness
///                                         strength x smoothstep(lo, hi, field), with or without rain (default 0 0.5 0.9)
/// rain.moisture_dry = 1                   drying exponent factor where the field is 1 (below 1 = damp places stay wet
///                                         longer after rain, 1 = the field does not change drying)
/// </code>
/// </summary>
public sealed class RainSettings
{
    public const string Prefix = "rain.";
    public const int MaxCells = 1024;
    /// <summary>Most droplets, times those of the types: the pools have room for them.</summary>
    public const int MaxSplash = 2;
    public const float MinSplashSize = 0.25f;
    public const float MaxSplashSize = 3f;

    public bool Enabled { get; set; }
    public RainState State { get; set; }
    public float Cell { get; set; } = 0.1f;
    public Vector2 Tilt { get; set; }
    public float Wall { get; set; } = 0.35f;
    public float Streaks { get; set; } = 0.6f;
    public float PuddleRadius { get; set; } = 1.5f;
    public float PuddleDepth { get; set; } = 0.04f;
    public float PuddleSlope { get; set; } = 0.08f;
    public float PuddleFlat { get; set; } = 0.35f;
    public float PuddleNoise { get; set; } = 0.6f;
    public float PuddleNoiseScale { get; set; } = 1.2f;
    public float PuddleDarken { get; set; } = 0.15f;
    /// <summary>Author masks x, z, radius, delta from the scene's <see cref="PuddleMaskComponent"/> entities: add delta (may be negative) to the potential inside the disc.</summary>
    public IReadOnlyList<Vector4> PuddleMasks { get; set; } = [];
    public float RippleLight { get; set; } = 0.7f;
    public float RippleDamp { get; set; } = 0.6f;
    public float RippleRadius { get; set; } = 0.05f;
    public float DropDensity { get; set; } = 0.5f;
    public float DropRadius { get; set; } = 0.012f;
    public float DropSlide { get; set; } = 0.05f;
    public float DripDrop { get; set; } = 0.5f;
    public float DripRate { get; set; } = 6f;
    public string DripType { get; set; } = "drip";
    public string FallType { get; set; } = "";
    public float FallRate { get; set; } = 3000f;
    public bool FallFollow { get; set; }
    /// <summary>rain.water: strength of the rings of rain on water.</summary>
    public float Water { get; set; } = 1f;
    public RainStorm Storm { get; set; } = new(1f, 5f, 1.2f, 0.03f, 1f, 0.25f);
    public Vector3 StormColor { get; set; } = new(0.2f, 0.215f, 0.24f);
    public string StormType { get; set; } = "";
    public string StormWaterType { get; set; } = "";
    public float StormWaterRate { get; set; } = 60f;
    /// <summary>rain.splash_ground: count and size of the droplets on the ground, times those of the types.</summary>
    public Vector2 SplashGround { get; set; } = Vector2.One;
    /// <summary>rain.splash_water: the same on water.</summary>
    public Vector2 SplashWater { get; set; } = Vector2.One;
    /// <summary>rain.moisture_wet strength: surface wetness where the moisture field reaches <see cref="MoistureWetHigh"/>.</summary>
    public float MoistureWet { get; set; }
    public float MoistureWetLow { get; set; } = 0.5f;
    public float MoistureWetHigh { get; set; } = 0.9f;
    /// <summary>rain.moisture_dry: factor on a material's drying exponent where the moisture field is 1.</summary>
    public float MoistureDry { get; set; } = 1f;

    /// <summary>How much of a storm there is at <paramref name="rain"/>, 0..1.</summary>
    public float StormShare(float rain) => Storm.Start >= 1f ? 0f : Math.Clamp((rain - Storm.Start) / (1f - Storm.Start), 0f, 1f);

    /// <summary>Share of rain.fall_rate that falls, without the drops a storm adds: all of it from the start of the storm on.</summary>
    public float FallShare(float rain) => Math.Clamp(rain / Storm.Start, 0f, 1f);

    public void Apply(ParamFile file)
    {
        Enabled = file.GetFloat("rain.enabled", Enabled ? 1f : 0f) >= 0.5f;
        if (file.TryGetString("rain.state", out var state))
        {
            var v = Floats("rain.state", state, 4);
            State = new RainState(Math.Clamp(v[0], 0f, 1f), Math.Clamp(v[1], 0f, 1f), Math.Clamp(v[2], 0f, 1f), MathF.Max(v[3], 0f));
        }
        Cell = Math.Clamp(file.GetFloat("rain.cell", Cell), 0.02f, 4f);
        if (file.TryGetString("rain.tilt", out var tilt))
        {
            var v = Floats("rain.tilt", tilt, 2);
            Tilt = new Vector2(Math.Clamp(v[0], -2f, 2f), Math.Clamp(v[1], -2f, 2f));
        }
        Wall = Math.Clamp(file.GetFloat("rain.wall", Wall), 0f, 1f);
        Streaks = Math.Clamp(file.GetFloat("rain.streaks", Streaks), 0f, 1f);
        PuddleRadius = Math.Clamp(file.GetFloat("rain.puddle_radius", PuddleRadius), 0.1f, 20f);
        PuddleDepth = Math.Clamp(file.GetFloat("rain.puddle_depth", PuddleDepth), 0.001f, 2f);
        PuddleSlope = Math.Clamp(file.GetFloat("rain.puddle_slope", PuddleSlope), 0f, 2f);
        PuddleFlat = Math.Clamp(file.GetFloat("rain.puddle_flat", PuddleFlat), 0f, 1f);
        PuddleNoise = Math.Clamp(file.GetFloat("rain.puddle_noise", PuddleNoise), 0f, 2f);
        PuddleNoiseScale = Math.Clamp(file.GetFloat("rain.puddle_noise_scale", PuddleNoiseScale), 0.05f, 50f);
        PuddleDarken = Math.Clamp(file.GetFloat("rain.puddle_darken", PuddleDarken), 0f, 1f);
        if (file.TryGetString("rain.ripples", out var ripples))
        {
            var v = Floats("rain.ripples", ripples, 3);
            RippleLight = Math.Clamp(v[0], 0f, 2f);
            RippleDamp = Math.Clamp(v[1], 0f, 1f);
            RippleRadius = Math.Clamp(v[2], 0.01f, 0.1f);
        }
        if (file.TryGetString("rain.drops", out var drops))
        {
            var v = Floats("rain.drops", drops, 2);
            DropDensity = Math.Clamp(v[0], 0f, 1f);
            DropRadius = Math.Clamp(v[1], 0.001f, 0.04f);
        }
        DropSlide = Math.Clamp(file.GetFloat("rain.drop_slide", DropSlide), 0f, 1f);
        DripDrop = Math.Clamp(file.GetFloat("rain.drip_drop", DripDrop), 0.05f, 100f);
        DripRate = Math.Clamp(file.GetFloat("rain.drip_rate", DripRate), 0f, 1000f);
        if (file.TryGetString("rain.drip_type", out var dripType))
            DripType = dripType;
        if (file.TryGetString("rain.fall_type", out var fallType))
            FallType = fallType;
        FallFollow = file.GetFloat("rain.fall_follow", FallFollow ? 1f : 0f) >= 0.5f;
        FallRate = Math.Clamp(file.GetFloat("rain.fall_rate", FallRate), 0f, 100000f);
        Water = Math.Clamp(file.GetFloat("rain.water", Water), 0f, 2f);
        if (file.TryGetString("rain.storm", out var storm))
        {
            var v = Floats("rain.storm", storm, 6);
            Storm = new RainStorm(Math.Clamp(v[0], 0.05f, 1f), Math.Clamp(v[1], 1f, 20f), Math.Clamp(v[2], 0f, 4f), Math.Clamp(v[3], 0f, 1f), Math.Clamp(v[4], 0f, 4f), Math.Clamp(v[5], 0f, 1f));
        }
        if (file.TryGetString("rain.storm_color", out var stormColor))
        {
            var v = Floats("rain.storm_color", stormColor, 3);
            StormColor = Vector3.Clamp(new Vector3(v[0], v[1], v[2]), Vector3.Zero, new Vector3(20f));
        }
        if (file.TryGetString("rain.storm_type", out var stormType))
            StormType = stormType;
        if (file.TryGetString("rain.storm_water_type", out var stormWaterType))
            StormWaterType = stormWaterType;
        StormWaterRate = Math.Clamp(file.GetFloat("rain.storm_water_rate", StormWaterRate), 0f, 400f);
        SplashGround = Splash(file, "rain.splash_ground", SplashGround);
        SplashWater = Splash(file, "rain.splash_water", SplashWater);
        if (file.TryGetString("rain.moisture_wet", out var moistureWet))
        {
            var v = Floats("rain.moisture_wet", moistureWet, 3);
            MoistureWet = Math.Clamp(v[0], 0f, 1f);
            MoistureWetLow = Math.Clamp(v[1], 0f, 1f);
            MoistureWetHigh = Math.Clamp(v[2], MoistureWetLow + 0.01f, 2f);
        }
        MoistureDry = Math.Clamp(file.GetFloat("rain.moisture_dry", MoistureDry), 0.05f, 4f);
    }

    /// <summary>Settings read from <paramref name="file"/> on top of the defaults.</summary>
    public static RainSettings Read(ParamFile file)
    {
        var settings = new RainSettings();
        settings.Apply(file);
        return settings;
    }

    private static Vector2 Splash(ParamFile file, string key, Vector2 current)
    {
        if (!file.TryGetString(key, out var text))
            return current;
        var v = Floats(key, text, 2);
        return new Vector2(Math.Clamp(v[0], 0f, MaxSplash), Math.Clamp(v[1], MinSplashSize, MaxSplashSize));
    }

    private static float[] Floats(string key, string text, int count)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != count)
            throw new FormatException($"'{key}': expected {count} numbers, got '{text}'");
        var values = new float[count];
        for (var i = 0; i < count; i++)
        {
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) || !float.IsFinite(values[i]))
                throw new FormatException($"'{key}': '{parts[i]}' is not a number");
        }
        return values;
    }
}
