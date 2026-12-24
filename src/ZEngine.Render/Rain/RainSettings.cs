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
/// Rain wetness tunables (docs/雨淋潮湿.md), the rain.* keys of the scene .params (missing keys keep the defaults). The
/// map keys (<c>rain.enabled</c>, <c>cell</c>, <c>tilt</c>, <c>puddle_radius</c>, <c>puddle_depth</c>, <c>puddle_slope</c>,
/// <c>drip_*</c>, <c>fall_*</c>) are read once when the scene loads (<see cref="RainMap"/>); the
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
/// rain.drops = density radius             droplets per 0.1 m cell (0..1) and droplet radius (m)
/// rain.drop_slide = 0.05                  share of time a droplet on a wall slides down
/// rain.drip_drop = 0.5                    height step (m) that makes an eave (上面湿、下面空)
/// rain.drip_rate = 6                      drips per second per metre of eave at full wetness
/// rain.drip_type = drip                   particle type of the eave drips ("" = none)
/// rain.fall_type =                        particle type of the falling rain ("" = none)
/// rain.fall_rate = 3000                   falling drops per second at full rain, over the whole scene; in a streamed
///                                         world and with fall_follow in a box of 32 x 32 m around the camera
/// rain.fall_follow = 0|1                  0 (default) = rain falls over what the rain map covers, 1 = around the camera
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
    public float DropDensity { get; set; } = 0.5f;
    public float DropRadius { get; set; } = 0.012f;
    public float DropSlide { get; set; } = 0.05f;
    public float DripDrop { get; set; } = 0.5f;
    public float DripRate { get; set; } = 6f;
    public string DripType { get; set; } = "drip";
    public string FallType { get; set; } = "";
    public float FallRate { get; set; } = 3000f;
    public bool FallFollow { get; set; }
    /// <summary>rain.moisture_wet strength: surface wetness where the moisture field reaches <see cref="MoistureWetHigh"/>.</summary>
    public float MoistureWet { get; set; }
    public float MoistureWetLow { get; set; } = 0.5f;
    public float MoistureWetHigh { get; set; } = 0.9f;
    /// <summary>rain.moisture_dry: factor on a material's drying exponent where the moisture field is 1.</summary>
    public float MoistureDry { get; set; } = 1f;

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
