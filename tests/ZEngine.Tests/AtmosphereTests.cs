using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Atmosphere profiles (D24) without a device: text, weights and hot reload.</summary>
public sealed class AtmosphereTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("zengine-atmos-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    internal static AtmosphereSet Set(string? clear, string rain)
    {
        var profiles = new List<AtmosphereProfile> { AtmosphereFile.Parse(rain, "rain", "rain.atmos") };
        if (clear != null)
            profiles.Add(AtmosphereFile.Parse(clear, "clear", "clear.atmos"));
        return new AtmosphereSet(profiles);
    }

    [Fact]
    public void TheTableIsInTheOrderOfTheFields()
    {
        Assert.Equal(Enum.GetValues<AtmosphereField>(), AtmosphereFile.Fields.Select(field => field.Field));
        Assert.Equal(AtmosphereSet.FieldCount, AtmosphereFile.Fields.Count);
        Assert.Equal(AtmosphereFile.Fields.Count, AtmosphereFile.Fields.Select(field => field.Key).Distinct().Count());
    }

    /// <summary>A key with the name of a .params key stands for the same setting.</summary>
    [Fact]
    public void SharedKeysMeanTheSameAsInTheParams()
    {
        foreach (var field in AtmosphereFile.Fields)
        {
            if (field.Key.StartsWith("sky.", StringComparison.Ordinal) || field.Key.StartsWith("sun.", StringComparison.Ordinal) || field.Field == AtmosphereField.ProbeSkyIntensity)
                continue;
            var settings = new RenderSettings();
            Assert.True(ParamFile.TryParse($"{field.Key} = 0.123\n", out var file, out var error), error);
            settings.Apply(file);
            Assert.Equal(0.123f, field.Base(settings));
        }
    }

    [Fact]
    public void WithoutProfilesTheSettingsHoldInEveryWeather()
    {
        var settings = new RenderSettings { FogDensity = 0.37f, PostVignette = 0.2f };
        var atmosphere = AtmosphereSet.Blend(null, settings, 0.8f, 0f);
        foreach (var field in AtmosphereFile.Fields)
            Assert.Equal(field.Base(settings), atmosphere[field.Field]);
        Assert.Equal(0, atmosphere.ShareCount);
        Assert.True(atmosphere.HasFog);
    }

    [Fact]
    public void ProfilesMixByTheWeightOfTheWeather()
    {
        var settings = new RenderSettings { FogDensity = 0.4f, FogMax = 0.7f, AmbientRow = "wall" };
        var set = Set("fog.density = 0\nsky.intensity = 2\nsky.row = far\n", "fog.density = 0.2\nsky.intensity = 0.5\nambient.row = none\n");
        var dry = AtmosphereSet.Blend(set, settings, 0f, 0f);
        Assert.Equal(0f, dry[AtmosphereField.FogDensity]);
        Assert.Equal(1, dry.ShareCount);
        var half = AtmosphereSet.Blend(set, settings, 0.25f, 0f);
        Assert.Equal(0.05f, half[AtmosphereField.FogDensity], 6);
        Assert.Equal(1.625f, half[AtmosphereField.SkyIntensity], 6);
        // In no file: as in the .params.
        Assert.Equal(0.7f, half[AtmosphereField.FogMax], 6);
        Assert.Equal(new AtmosphereShare(AtmosphereSet.Clear, "far", null, 0.75f), half.Shares[0]);
        Assert.Equal(new AtmosphereShare(AtmosphereSet.Rain, null, "none", 0.25f), half.Shares[1]);
        var full = AtmosphereSet.Blend(set, settings, 1f, 0f);
        Assert.Equal((1, 0.2f, 0.5f), (full.ShareCount, full[AtmosphereField.FogDensity], full[AtmosphereField.SkyIntensity]));
        // Without clear.atmos dry weather is what the .params say.
        Assert.Equal(0.4f, AtmosphereSet.Blend(Set(null, "fog.density = 0\n"), settings, 0f, 0f)[AtmosphereField.FogDensity]);
    }

    [Fact]
    public void AWeatherWithoutFogSkipsIt()
    {
        var settings = new RenderSettings();
        var set = Set("fog.density = 0\nfog.height_density = 0\n", "fog.density = 0.1\n");
        Assert.False(AtmosphereSet.Blend(set, settings, 0f, 0f).HasFog);
        Assert.True(AtmosphereSet.Blend(set, settings, 0.01f, 0f).HasFog);
    }

    /// <summary>Four profiles, two by day and two at night; a missing one gives its share to the one it looks like.</summary>
    [Fact]
    public void RainAndNightAreMixedTogether()
    {
        static AtmosphereSet Files(params (string Weather, string Text)[] files) => new([.. files.Select(file => AtmosphereFile.Parse(file.Text, file.Weather, file.Weather))]);
        var settings = new RenderSettings { FogDensity = 0.8f };
        (string, string)[] all = [("clear", "fog.density = 0.1\n"), ("rain", "fog.density = 0.2\n"), ("night", "fog.density = 0.4\nfog.max = 0.5\nsky.row = moon\n"), ("night_rain", "fog.density = 0.6\n")];
        var set = Files(all);
        Assert.Equal(new Vector4(0.1875f, 0.0625f, 0.5625f, 0.1875f), set.WeightsOf(0.25f, 0.75f));
        Assert.Equal(0.1f * 0.1875f + 0.2f * 0.0625f + 0.4f * 0.5625f + 0.6f * 0.1875f, AtmosphereSet.Blend(set, settings, 0.25f, 0.75f)[AtmosphereField.FogDensity], 6);
        // The rainy night leaves fog.max and the row to the night.
        var rainyNight = AtmosphereSet.Blend(set, settings, 1f, 1f);
        Assert.Equal((0.6f, 0.5f, "moon"), (rainyNight[AtmosphereField.FogDensity], rainyNight[AtmosphereField.FogMax], rainyNight.Shares[0].SkyRow));

        Assert.Equal(new Vector4(0.25f, 0f, 0.75f, 0f), Files(all[0], all[2]).WeightsOf(0.5f, 0.75f));
        Assert.Equal(new Vector4(0.75f, 0.25f, 0f, 0f), Files(all[1]).WeightsOf(0.25f, 0.75f));
        Assert.Throws<FormatException>(() => Files(all[3]));
    }

    [Theory]
    [InlineData("fog.densty = 1\n", "'fog.densty' is not a key")]
    [InlineData("fog.enabled = 1\n", "'fog.enabled' is not a key")]
    [InlineData("sky.fog = 2\n", "is not a number from 0 to 1")]
    [InlineData("fog.density = -1\n", "is not a number from 0")]
    [InlineData("fog.density = nan\n", "is not a number from 0")]
    [InlineData("sky.intensity = bright\n", "is not a number from 0")]
    public void MistakesAreNamed(string text, string message)
    {
        var error = Assert.Throws<FormatException>(() => AtmosphereFile.Parse(text, "rain", "atmos/rain.atmos"));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Contains("atmos/rain.atmos: line 1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AProfileNeedsAWeather()
    {
        var error = Assert.Throws<FormatException>(() => new AtmosphereSet([AtmosphereFile.Parse("", "frogs", "frogs.atmos")]));
        Assert.Contains("no weather 'frogs'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSourceFollowsTheFolder()
    {
        var log = new StringWriter();
        var settings = new RenderSettings();
        Assert.True(ParamFile.TryParse("scene.atmosphere = atmos\n", out var file, out _));
        var atmos = Directory.CreateDirectory(Path.Combine(_folder, "atmos")).FullName;
        var rain = Path.Combine(atmos, "rain.atmos");
        File.WriteAllText(rain, "fog.density = 0.1\n");
        var palettes = new PaletteSource(settings, _folder, log);
        var source = new AtmosphereSource(settings, palettes, log);
        Assert.Null(settings.Atmosphere);
        Assert.False(source.Poll(settings));

        settings.Apply(file);
        Assert.True(source.Poll(settings));
        Assert.Single(settings.Atmosphere!.Profiles);
        Assert.False(source.Poll(settings));

        File.WriteAllText(Path.Combine(atmos, "clear.atmos"), "fog.density = 0\n");
        Assert.True(source.Poll(settings));
        Assert.Equal(2, settings.Atmosphere.Profiles.Count);

        // Broken: said once, the picture stays.
        File.WriteAllText(rain, "fog.density = thick\n");
        Assert.False(source.Poll(settings));
        Assert.False(source.Poll(settings));
        Assert.Equal(0.1f, AtmosphereSet.Blend(settings.Atmosphere, settings, 1f, 0f)[AtmosphereField.FogDensity]);
        Assert.Single(log.ToString().Split('\n'), line => line.StartsWith("atmosphere error", StringComparison.Ordinal));
        File.WriteAllText(rain, "sky.row = no_such_row\n");
        Assert.False(source.Poll(settings));
        Assert.Contains("has no row 'no_such_row'", log.ToString(), StringComparison.Ordinal);

        File.WriteAllText(rain, "fog.density = 0.25\n");
        Assert.True(source.Poll(settings));
        Assert.Equal(0.25f, AtmosphereSet.Blend(settings.Atmosphere, settings, 1f, 0f)[AtmosphereField.FogDensity]);
        settings.AtmosphereFolder = "none";
        Assert.True(source.Poll(settings));
        Assert.Null(settings.Atmosphere);
        settings.AtmosphereFolder = "missing";
        Assert.False(source.Poll(settings));
        Assert.Throws<FileNotFoundException>(() => new AtmosphereSource(settings, palettes, log));
    }

    [Fact]
    public void SkyFogGoesFromNoneToThatOfASurface()
    {
        Assert.Equal((1f, 0f), FogMath.Sky(0.4f, 1f, 0f, 3f));
        var (t, s) = FogMath.Sky(0.4f, 1f, 1f, 0f);
        Assert.Equal(0.4f, t, 5);
        Assert.Equal(1f, s, 5);
        var (behind, _) = FogMath.Sky(0.4f, 1f, 1f, 1f);
        Assert.Equal(0.16f, behind, 5);
        // The cap of the fog holds, and without fog the bias adds none.
        Assert.Equal(0.3f, FogMath.Sky(0.4f, 0.7f, 1f, 5f).Transmittance, 5);
        Assert.Equal(1f, FogMath.Sky(1f, 0.7f, 1f, 5f).Transmittance, 5);
    }
}

/// <summary>What the shaders make of the atmosphere profiles.</summary>
[Trait("Category", "Gpu")]
public sealed class AtmosphereGpuTests
{
    private static readonly Vector3 _skyColor = new(0.8f, 0.5f, 0.2f);

    private static Scene SkyPlane(EmissiveKind kind)
    {
        var scene = BuiltinScenes.FogPlane();
        scene.Materials[0] = scene.Materials[0] with { Emissive = true, EmissiveColor = _skyColor, EmissiveKind = kind };
        return scene;
    }

    private static RenderSettings Fogged(string profile, float rain = 1f) => new()
    {
        FogEnabled = true, FogDensity = 0.02f, FogHeightDensity = 0f, FogMax = 1f, Exposure = 0f, BloomEnabled = false,
        Atmosphere = AtmosphereTests.Set(null, profile), Rain = { State = new RainState(rain, 0f, 0f, 0f) },
    };

    private static Vector3 Center(HeadlessResult result)
    {
        Assert.Equal(0, result.GpuErrors);
        var i = (result.Height / 2 * result.Width + result.Width / 2) * 4;
        return new Vector3(result.Pixels[i], result.Pixels[i + 1], result.Pixels[i + 2]);
    }

    private static Vector3 Center(string profile, float rain = 1f, EmissiveKind kind = EmissiveKind.Sky) => Center(Headless.Render(SkyPlane(kind), 64, 64, Fogged(profile, rain)));

    private static void Near(Vector3 linear, Vector3 found, float tolerance = 3f)
    {
        var (r, g, b) = ColorMath.ToDisplay(linear);
        Assert.InRange(Vector3.Distance(new Vector3(r, g, b), found), 0f, tolerance);
    }

    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(0.5f, 0f)]
    [InlineData(1f, 0f)]
    [InlineData(1f, 1f)]
    public void SkyPanelsAreFoggedBySkyFog(float share, float bias)
    {
        var settings = Fogged("");
        var t = MathF.Exp(-settings.FogDensity * (50f - settings.FroxelNear));
        var s = settings.FogAlbedo * settings.FogInscatterScale * ColorMath.Luminance(settings.Ambient) * (1f - t);
        var (sky, scale) = FogMath.Sky(t, 1f, share, bias);
        var found = Center(FormattableString.Invariant($"sky.fog = {share}\nsky.fog_bias = {bias}\n"));
        Near(_skyColor * sky + new Vector3(s * scale), found);
        if (share == 1f && bias == 0f)
            Assert.InRange(Vector3.Distance(found, Center("", kind: EmissiveKind.Lamp)), 0f, 1f);
    }

    /// <summary>sky.intensity and the rows, half and half in OKLab at rain 0.5 (dry weather keeps the color of the material).</summary>
    [Fact]
    public void SkyColorComesFromTheRowsOfTheProfiles()
    {
        Near(_skyColor * 0.5f, Center("sky.intensity = 0.5\n"));
        OkLab.TryParseHex(BuiltinScenes.FogPlaneFogHex, out var srgb);
        var row = OkLab.SrgbToLinear(srgb);
        Near(row, Center("sky.row = fog\n"));
        var half = OkLab.ToLinearSrgb((OkLab.FromLinearSrgb(row) + OkLab.FromLinearSrgb(_skyColor)) * 0.5f);
        Near(half, Center("sky.row = fog\n", 0.5f));
        Near(_skyColor, Center("sky.row = fog\n", 0f));
    }

    /// <summary>Profiles that say what the .params say change no picture.</summary>
    [Fact]
    public void EmptyProfilesChangeNothing()
    {
        var settings = new RenderSettings { FogEnabled = true, FogDensity = 0.05f, BloomEnabled = true, PostVignette = 0.3f };
        var plain = Headless.Render(BuiltinScenes.ShadowBox(), 96, 64, settings, frames: 3);
        settings.Atmosphere = AtmosphereTests.Set("", "");
        settings.Rain.State = new RainState(0.5f, 0f, 0f, 0f);
        var profiled = Headless.Render(BuiltinScenes.ShadowBox(), 96, 64, settings, frames: 3);
        Assert.Equal(0, plain.GpuErrors + profiled.GpuErrors);
        Assert.Equal(plain.Pixels, profiled.Pixels);
    }

    /// <summary>
    /// The light that the probes hold of the sun goes with sun.intensity, without a new bake: at 0 a scene lit by the sun
    /// alone has no bounce left, at 0.5 half of it.
    /// </summary>
    [Fact]
    public void TheBounceOfTheSunFollowsItsIntensity()
    {
        float Bounce(string? profile)
        {
            var scene = BuiltinScenes.ShadowBox();
            scene.Materials[0] = scene.Materials[0] with { AverageColor = new Vector3(0.7f) };
            // The sun is straight above: this wall only has what comes back from the ground.
            scene.Meshes.Add(BuiltinScenes.Box("wall", new Vector3(-10f, 0f, -3.5f), new Vector3(10f, 6f, -3f)));
            scene.Instances.Add(new MeshInstance(scene.Meshes.Count - 1, Matrix4x4.Identity, Vector4.One, 0));
            var settings = new RenderSettings { ProbeEnabled = true, ProbeSpacing = 1f, ProbeRays = 64, ProbeBounces = 2, ClearColor = Vector3.Zero, Ambient = Vector3.Zero, AoStrength = 0f, BloomEnabled = false, Exposure = 0.5f, DebugView = DebugView.Indirect };
            if (profile != null)
                (settings.AtmosphereFolder, settings.Atmosphere) = ("atmos", AtmosphereTests.Set(null, profile));
            settings.Rain.State = new RainState(1f, 0f, 0f, 0f);
            var result = Headless.Render(scene, 96, 64, settings);
            Assert.Equal(0, result.GpuErrors);
            return (float)Enumerable.Range(0, 96 * 64).Average(i => result.Pixels[i * 4 + 1]);
        }

        var plain = Bounce(null);
        Assert.True(plain > 5f, $"there is a bounce to see: {plain}");
        Assert.Equal(plain, Bounce("sun.intensity = 1\n"), 1);
        Assert.InRange(Bounce("sun.intensity = 0.5\n"), 1f, plain - 2f);
        Assert.InRange(Bounce("sun.intensity = 0\n"), 0f, 0.5f);
    }

    /// <summary>From dry to rain everything the profiles hold moves: the picture changes a little with every step, and always the same way.</summary>
    [Fact]
    public void FromDryToRainThePictureChangesInSmallSteps()
    {
        var atmosphere = AtmosphereTests.Set("fog.density = 0\nfog.height_density = 0\nsun.intensity = 1\nsun.angle_deg = 1\nbloom.intensity = 0.05\nsky.intensity = 1\n", "fog.density = 0.08\nfog.height_density = 0\nsun.intensity = 0.2\nsun.angle_deg = 15\nbloom.intensity = 0.2\nsky.intensity = 0.3\nsky.fog = 1\npost.vignette = 0.5\n");
        HeadlessResult Draw(float rain)
        {
            var scene = BuiltinScenes.ShadowBox();
            scene.Materials.Add(new Material("sky", 0, 0f, _skyColor, false) { Emissive = true, EmissiveColor = _skyColor, EmissiveKind = EmissiveKind.Sky });
            scene.Meshes.Add(BuiltinScenes.Box("panel", new Vector3(-30f, -5f, -31f), new Vector3(30f, 30f, -30f)));
            scene.Instances.Add(new MeshInstance(scene.Meshes.Count - 1, Matrix4x4.Identity, new Vector4(_skyColor, 1f), scene.Materials.Count - 1));
            return Headless.Render(scene, 96, 64, new RenderSettings { FogEnabled = true, BloomEnabled = true, Atmosphere = atmosphere, Rain = { State = new RainState(rain, 0f, 0f, 0f) } });
        }

        static double Difference(byte[] a, byte[] b) => a.Zip(b, (x, y) => Math.Abs(x - y)).Average();
        var pictures = Enumerable.Range(0, 21).Select(i => Draw(i / 20f)).ToList();
        Assert.All(pictures, picture => Assert.Equal(0, picture.GpuErrors));
        Assert.Equal(pictures[7].Pixels, Draw(7 / 20f).Pixels);
        var whole = Difference(pictures[0].Pixels, pictures[^1].Pixels);
        Assert.True(whole > 15, $"dry and rain differ by {whole}");
        var steps = pictures.Zip(pictures.Skip(1), (a, b) => Difference(a.Pixels, b.Pixels)).ToList();
        Assert.True(steps.Max() < whole * 0.2 && steps.Min() > 0, $"{whole}: {string.Join(' ', steps.Select(step => step.ToString("F2")))}");
    }
}
