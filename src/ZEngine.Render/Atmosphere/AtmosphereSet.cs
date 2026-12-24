using System.Numerics;
using System.Runtime.CompilerServices;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>The numbers of a frame by <see cref="AtmosphereField"/>.</summary>
[InlineArray(AtmosphereSet.FieldCount)]
public struct AtmosphereValues
{
    private float _first;
}

/// <summary>A profile's share of a frame and its rows (null = as <see cref="AtmosphereProfile"/> says).</summary>
public readonly record struct AtmosphereShare(string Weather, string? SkyRow, string? AmbientRow, float Weight);

[InlineArray(AtmosphereSet.MaxProfiles)]
public struct AtmosphereShares
{
    private AtmosphereShare _first;
}

/// <summary>What the profiles of the current weather add up to.</summary>
public struct Atmosphere
{
    public AtmosphereValues Values;

    /// <summary>The first <see cref="ShareCount"/> are in use; none without profiles.</summary>
    public AtmosphereShares Shares;
    public int ShareCount;

    public readonly float this[AtmosphereField field] => Values[(int)field];

    /// <summary>Shares of <see cref="AtmosphereSet.Weathers"/>, together 1; 0 without profiles.</summary>
    public readonly Vector4 Weights
    {
        get
        {
            var weights = Vector4.Zero;
            for (var share = 0; share < ShareCount; share++)
            {
                for (var weather = 0; weather < AtmosphereSet.MaxProfiles; weather++)
                {
                    if (Shares[share].Weather == AtmosphereSet.Weathers[weather])
                        weights[weather] += Shares[share].Weight;
                }
            }
            return weights;
        }
    }

    /// <summary>The air holds something: with profiles a weather may have no fog at all, and its passes are skipped.</summary>
    public readonly bool HasFog => ShareCount == 0 || this[AtmosphereField.FogDensity] > 0f || this[AtmosphereField.FogHeightDensity] > 0f;
}

/// <summary>
/// The atmosphere profiles of a scene (D24, 预研规划 "D24 大气档案"). The simulation gives how much it rains (weather.rain) and
/// how much of the night it is (<see cref="DayTimes.Night"/>, docs/昼夜系统.md); the four products are the weights of
/// <see cref="Clear"/>, <see cref="Rain"/>, <see cref="Night"/> and <see cref="NightRain"/>. Numbers are mixed by weight here,
/// the colors of the rows in OKLab by the shader (atmosphere_* in scene_common.wgsl). Immutable.
/// </summary>
public sealed class AtmosphereSet
{
    /// <summary>MAX_ATMOSPHERES of common.wgsl.</summary>
    public const int MaxProfiles = 4;
    public const int FieldCount = (int)AtmosphereField.Dither + 1;

    /// <summary>A dry day; without a file of that name it is what the .params say.</summary>
    public const string Clear = "clear";

    /// <summary>A rainy day; without a file it looks like a dry one.</summary>
    public const string Rain = "rain";

    /// <summary>A dry night; without a file it does not get dark.</summary>
    public const string Night = "night";

    /// <summary>A rainy night; what its file leaves out, or without a file, it is like a dry night.</summary>
    public const string NightRain = "night_rain";

    private readonly AtmosphereProfile _clear;
    private readonly AtmosphereProfile? _rain;
    private readonly AtmosphereProfile? _night;
    private readonly AtmosphereProfile? _nightRain;

    public AtmosphereSet(IReadOnlyList<AtmosphereProfile> profiles)
    {
        Profiles = profiles;
        foreach (var profile in profiles)
        {
            if (!Weathers.Contains(profile.Weather))
                throw new FormatException($"there is no weather '{profile.Weather}' for a profile (known: {string.Join(", ", Weathers)})");
        }
        _clear = Find(Clear) ?? new AtmosphereProfile(Clear, new float?[FieldCount], null, null);
        _rain = Find(Rain);
        _night = Find(Night);
        _nightRain = Find(NightRain);
        if (_nightRain == null)
            return;
        if (_night == null)
            throw new FormatException($"a profile '{NightRain}' needs one for '{Night}': it holds what is different when it rains");
        _nightRain = _nightRain with { Values = [.. _nightRain.Values.Zip(_night.Values, (own, night) => own ?? night)], SkyRow = _nightRain.SkyRow ?? _night.SkyRow, AmbientRow = _nightRain.AmbientRow ?? _night.AmbientRow };
    }

    /// <summary>Names a profile can have, in the order of <see cref="WeightsOf"/>.</summary>
    public static IReadOnlyList<string> Weathers { get; } = [Clear, Rain, Night, NightRain];

    /// <summary>As the files say.</summary>
    public IReadOnlyList<AtmosphereProfile> Profiles { get; }

    /// <summary>The atmosphere when it rains <paramref name="rain"/> and it is <paramref name="night"/> (both 0 to 1); without profiles the values of <paramref name="settings"/>.</summary>
    public static Atmosphere Blend(AtmosphereSet? set, RenderSettings settings, float rain, float night) => Blend(set, settings, set?.WeightsOf(rain, night) ?? Vector4.Zero);

    /// <summary>The atmosphere with the shares <paramref name="weights"/> (together 1) of <see cref="Weathers"/>; one without a profile counts for the one it looks like.</summary>
    public static Atmosphere Blend(AtmosphereSet? set, RenderSettings settings, Vector4 weights)
    {
        var result = new Atmosphere();
        if (set != null)
        {
            var night = set._night ?? set._clear;
            Add(ref result, set._clear, settings, weights.X);
            Add(ref result, set._rain ?? set._clear, settings, weights.Y);
            Add(ref result, night, settings, weights.Z);
            Add(ref result, set._nightRain ?? night, settings, weights.W);
            return result;
        }
        for (var i = 0; i < FieldCount; i++)
            result.Values[i] = AtmosphereFile.Fields[i].Base(settings);
        return result;
    }

    /// <summary>Weights of <see cref="Weathers"/>, together 1; the share of a missing file goes to the one it looks like.</summary>
    public Vector4 WeightsOf(float rain, float night)
    {
        rain = Math.Clamp(rain, 0f, 1f);
        night = _night == null ? 0f : Math.Clamp(night, 0f, 1f);
        var byDay = _rain == null ? 0f : rain;
        var atNight = _nightRain == null ? 0f : rain;
        return new Vector4((1f - night) * (1f - byDay), (1f - night) * byDay, night * (1f - atNight), night * atNight);
    }

    /// <summary>What <paramref name="weather"/> looks like: its file with what it takes over from another; null without a file.</summary>
    public AtmosphereProfile? ProfileOf(string weather) => weather switch
    {
        Clear => Find(Clear),
        Rain => _rain,
        Night => _night,
        NightRain => _nightRain,
        _ => null,
    };

    private AtmosphereProfile? Find(string weather) => Profiles.FirstOrDefault(profile => profile.Weather == weather);

    private static void Add(ref Atmosphere sum, AtmosphereProfile profile, RenderSettings settings, float weight)
    {
        if (weight <= 0f)
            return;
        sum.Shares[sum.ShareCount++] = new AtmosphereShare(profile.Weather, profile.SkyRow, profile.AmbientRow, weight);
        for (var i = 0; i < FieldCount; i++)
            sum.Values[i] += weight * (profile.Values[i] ?? AtmosphereFile.Fields[i].Base(settings));
    }
}
