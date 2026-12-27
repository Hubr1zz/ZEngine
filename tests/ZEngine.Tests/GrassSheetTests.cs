using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.WebGPU;

namespace ZEngine.Tests;

/// <summary>The grass sheet's parameters: the C# table, the struct and the WGSL struct are one list, and the scene's file has it all.</summary>
public sealed class GrassSheetParamsTests
{
    [Fact]
    public void TableStructAndShaderHaveTheSameFieldsInTheSameOrder()
    {
        var body = Regex.Match(ShaderLibrary.Load("sheet_common.wgsl"), @"struct GrassSheetParams \{(.*?)\n\}", RegexOptions.Singleline).Groups[1].Value;
        var shader = Regex.Matches(body, @"^\s*(\w+)\s*:\s*f32", RegexOptions.Multiline).Select(match => match.Groups[1].Value).ToList();
        Assert.Equal(GrassSheetParams.All.Select(param => param.Name), shader);
        var fields = typeof(GrassSheetParams).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        Assert.Equal(shader.Select(name => name.Replace("_", "")), fields.Select(field => field.Name.ToLowerInvariant()));
        Assert.Equal(shader.Count * sizeof(float), Unsafe.SizeOf<GrassSheetParams>());
        // WGSL aligns the arrays behind the parameters to 16 bytes.
        Assert.Equal(0, (int)System.Runtime.InteropServices.Marshal.OffsetOf<GrassSheetUniforms>(nameof(GrassSheetUniforms.GustShapes)) % 16);
    }

    [Fact]
    public void ParamsFileSetsAndClampsValues()
    {
        var settings = new GrassSheetSettings();
        Apply(settings, "sheet.blade_length = 2\nsheet.canopy_height = nan\nsheet.msaa = 3\nsheet.enabled = 0\n");
        Assert.Equal(2f, settings.Params.BladeLength);
        Assert.Equal(new GrassSheetParams().CanopyHeight, settings.Params.CanopyHeight);
        Assert.Contains(settings.Msaa, new[] { 1, 4 });
        Assert.False(settings.Enabled);
    }

    [Fact]
    public void RampsComeFromPaletteRowsWhereTheyExist()
    {
        var blue = new PaletteRow("blue", 3, false, [new PaletteStop(0f, Vector3.Zero), new PaletteStop(1f, Vector3.UnitZ)], Vector3.UnitZ, 0, 0f);
        var palette = new Palette("test", [blue]);
        var settings = new GrassSheetSettings();
        var own = GrassSheetRamp.Bake(settings, palette);
        Apply(settings, "sheet.lit_row = blue 0.5 1\nsheet.shadow_row = missing\nsheet.sunlit_row = blue 0 1\n");
        Assert.Equal(new GrassSheetRow("blue", 0.5f, 1f), settings.LitRow);
        var baked = GrassSheetRamp.Bake(settings, palette);
        var texels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(baked);
        var middle = OkLab.ToLinearSrgb(blue.SampleOkLab(0.5f));
        Assert.Equal(middle.Z, (float)texels[2], 3);
        Assert.Equal(1f, (float)texels[(GrassSheetRamp.Width - 1) * 4 + 2], 2);
        Assert.Equal(1f, GrassSheetRamp.RowSunlit(settings, palette)!.Value.Z, 2);
        // A row the palette does not have leaves the sheet's own steps.
        var half = own.Length / 2;
        Assert.Equal(own.AsSpan(half).ToArray(), baked.AsSpan(half).ToArray());
        Apply(settings, "sheet.lit_row = blue 0.5\n");
        Assert.Equal(0.5f, settings.LitRow.From);
        Apply(settings, "sheet.lit_row = none\n");
        Assert.Equal(GrassSheetRow.None, settings.LitRow);
    }

    internal static void Apply(GrassSheetSettings settings, string text)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, text);
            settings.Apply(ParamFile.Load(path), null);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AnEditOfTheSheetNeedsAFullLoad()
    {
        var scene = SceneLoader.Load(TestScenes.Compose("entity.ground.grass_sheet.size = 100\n"), TestRepo.Root, TextWriter.Null);
        Assert.NotNull(SceneLoader.Update(scene.Source!, scene, new SceneCache(), TextWriter.Null));
        Assert.Null(SceneLoader.Update(TestScenes.Compose("entity.ground.grass_sheet.size = 60\n"), scene, new SceneCache(), TextWriter.Null));
    }
}

/// <summary>The grass sheet scene and SMAA on the GPU.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class GrassSheetTests(ITestOutputHelper output)
{
    private const int Width = 320;
    private const int Height = 180;
    private static readonly CameraPose _camera = new(new Vector3(0f, 3.2f, 6f), 0f, -0.42f);

    private static RenderSettings Settings(int msaa = 4, bool smaa = false) => new() { TaaEnabled = false, BloomEnabled = false, FogEnabled = false, ProbeEnabled = false, SmaaEnabled = smaa, Sheet = { Msaa = msaa } };

    private static Scene Field(bool sheet = true, string more = "")
    {
        var text = "entity.sun.transform.rotation = -14 160 0\nentity.sun.light.type = directional\nentity.sun.light.intensity = 1.6\nentity.box.transform.position = 2.2 1 -0.25\nentity.box.box.size = 2 2 2\n";
        if (sheet)
            text += "entity.ground.grass_sheet.size = 100\n";
        return SceneLoader.Load(TestScenes.Compose(text + more), TestRepo.Root, TextWriter.Null);
    }

    private static byte[] Render(GpuDevice gpu, Scene scene, RenderSettings settings, CameraPose? camera = null, int frames = 3)
    {
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        using var readback = new Readback(gpu, Width, Height);
        for (var i = 0; i < frames; i++)
            renderer.Render(target, camera ?? _camera, settings, readback);
        Assert.Equal(0, gpu.ErrorCount);
        return (byte[])readback.Pixels.Clone();
    }

    private static double GreenShare(byte[] pixels)
    {
        var green = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 1] > pixels[i] + 10 && pixels[i + 1] > pixels[i + 2] + 10)
                green++;
        }
        return green / (pixels.Length / 4.0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void GrassCoversTheGround(int msaa)
    {
        using var gpu = GpuDevice.Create(null);
        var with = GreenShare(Render(gpu, Field(), Settings(msaa)));
        var without = GreenShare(Render(gpu, Field(false), Settings(msaa)));
        output.WriteLine($"green share {with:P1}, without a sheet {without:P1}");
        Assert.True(with > 0.6, $"green share {with:P1}");
        Assert.True(without < 0.05, $"green share without a sheet {without:P1}");
    }

    [Fact]
    public void MsaaSoftensTheGrassAndSmaaTheBox()
    {
        using var gpu = GpuDevice.Create(null);
        var raw = Render(gpu, Field(), Settings(1));
        var msaa = Render(gpu, Field(), Settings(4));
        Assert.True(Contrast(msaa) < 0.85 * Contrast(raw), $"contrast {Contrast(raw):F2} -> {Contrast(msaa):F2} with MSAA");
        // Without grass only the box has edges: SMAA must blend some of its pixels and leave its faces alone.
        var box = Render(gpu, Field(false), Settings());
        var smooth = Render(gpu, Field(false), Settings(smaa: true));
        var changed = 0;
        for (var i = 0; i < box.Length; i += 4)
        {
            if (Math.Abs(box[i] - smooth[i]) > 2)
                changed++;
        }
        output.WriteLine($"contrast {Contrast(raw):F2} -> {Contrast(msaa):F2}, SMAA changed {changed} pixel(s)");
        Assert.InRange(changed, 20, Width * Height / 50);
    }

    [Fact]
    public void SunReachLightsTipsInShadowAndNothingElse()
    {
        using var gpu = GpuDevice.Create(null);
        var settings = Settings(1);
        settings.Sheet.Debug = GrassSheetDebug.Shadow;
        var reaching = Render(gpu, Field(), settings);
        GrassSheetParamsTests.Apply(settings.Sheet, "sheet.sun_reach = 0\n");
        var plain = Render(gpu, Field(), settings);
        var lit = 0;
        var darker = 0;
        for (var i = 0; i < plain.Length; i += 4)
        {
            if (reaching[i] > plain[i] + 20)
                lit++;
            if (reaching[i] < plain[i] - 20)
                darker++;
        }
        output.WriteLine($"{lit} pixel(s) lit by sun_reach, {darker} darker");
        Assert.True(lit > 200, $"{lit} pixel(s) lit");
        Assert.True(darker < lit / 20, $"{darker} pixel(s) darker");
    }

    [Fact]
    public void GoldBladesFlashInsteadOfShiningAllTheTime()
    {
        using var gpu = GpuDevice.Create(null);
        const string gold = "sheet.gold = 5 0 5\nsheet.gold_tuft_chance = 1\nsheet.gold_per_tuft = 10\n";
        var steady = Settings(1);
        GrassSheetParamsTests.Apply(steady.Sheet, gold);
        var sparkling = Settings(1);
        GrassSheetParamsTests.Apply(sparkling.Sheet, gold + "sheet.gold_sparkle = 1\n");
        var focused = Settings(1);
        GrassSheetParamsTests.Apply(focused.Sheet, gold + "sheet.gold_tip_focus = 6\n");
        var all = Magenta(Render(gpu, Field(), steady));
        var flashing = Magenta(Render(gpu, Field(), sparkling));
        var tips = Magenta(Render(gpu, Field(), focused));
        output.WriteLine($"gold pixels: {all} steady, {flashing} sparkling, {tips} at the tips");
        Assert.True(all > 50, $"{all} gold pixel(s)");
        Assert.InRange(flashing, 1, all * 3 / 4);
        Assert.InRange(tips, 1, all * 3 / 4);
    }

    [Fact]
    public void RainTakesTheSunAndTheGoldOffTheGrass()
    {
        using var gpu = GpuDevice.Create(null);
        const string gold = "sheet.gold = 5 0 5\nsheet.gold_tuft_chance = 1\nsheet.gold_per_tuft = 10\n";
        var untouched = Settings(1);
        GrassSheetParamsTests.Apply(untouched.Sheet, gold);
        untouched.Rain.Enabled = true;
        untouched.Rain.State = new RainState(1f, 1f, 1f, 0f);
        var rainy = Settings(1);
        GrassSheetParamsTests.Apply(rainy.Sheet, gold + "sheet.rain = 1\n");
        rainy.Rain.Enabled = true;
        rainy.Rain.State = untouched.Rain.State;
        var dry = Render(gpu, Field(), untouched);
        var wet = Render(gpu, Field(), rainy);
        output.WriteLine($"mean green {MeanGreen(dry):F1} dry, {MeanGreen(wet):F1} wet, gold {Magenta(dry)} -> {Magenta(wet)}");
        Assert.True(MeanGreen(wet) < 0.8 * MeanGreen(dry), $"mean green {MeanGreen(dry):F1} -> {MeanGreen(wet):F1}");
        Assert.True(Magenta(dry) > 50);
        Assert.Equal(0, Magenta(wet));
    }

    [Fact]
    public void FollowingRainFallsFarFromTheRainMap()
    {
        using var gpu = GpuDevice.Create(null);
        // Looks away from the scene, so the rain over its map is not in the picture.
        var camera = new CameraPose(new Vector3(0f, 3f, 40f), MathF.PI, 0f);
        var none = Falling(false, 0f);
        var over = Falling(false, 1f);
        var following = Falling(true, 1f);
        Assert.Equal(none, over);
        Assert.NotEqual(none, following);

        byte[] Falling(bool follow, float rain)
        {
            // Without the sheet: its pictures differ from run to run.
            var scene = Field(false);
            var settings = Settings(1);
            settings.Rain.Enabled = true;
            settings.Rain.FallType = "rain";
            settings.Rain.DripType = "";
            settings.Rain.FallFollow = follow;
            settings.Rain.State = new RainState(rain, 0f, 0f, 0f);
            scene.Rain = RainMap.Build(scene, settings.Rain);
            scene.Particles = RainScene.AddEmitters(new ParticleScene { Types = new Dictionary<string, ParticleType>(), Emitters = [] }, scene.Rain, settings.Rain, Path.Combine(TestRepo.Root, "testbed/assets/particles"));
            return Render(gpu, scene, settings, camera, 90);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void TheEngineFogCoversTheGrass(int msaa)
    {
        using var gpu = GpuDevice.Create(null);
        var settings = Settings(msaa);
        settings.FogEnabled = true;
        settings.FogMax = 1f;
        settings.FogInscatterScale = 0f;
        settings.FogDensity = 0.1f;
        var clear = Render(gpu, Field(), Settings(msaa));
        var foggy = Render(gpu, Field(), settings);
        // Black fog: what is further away keeps less of its green. Rows below the horizon, far and near.
        var far = RowGreen(foggy, 60) / RowGreen(clear, 60);
        var near = RowGreen(foggy, Height - 10) / RowGreen(clear, Height - 10);
        output.WriteLine($"green left: far {far:P0}, near {near:P0}");
        Assert.InRange(near, 0.3, 0.95);
        Assert.True(far < 0.8 * near, $"green left far {far:P0}, near {near:P0}");
    }

    [Fact]
    public void AtmosphereProfilesDarkenTheGrassAndItsSky()
    {
        using var gpu = GpuDevice.Create(null);
        var level = _camera with { Pitch = 0f };
        var plain = Render(gpu, Field(), Settings(1), level);
        var clear = Render(gpu, Field(), Weather("night", "", 12f), level);
        var night = Render(gpu, Field(), Weather("night", "sun.intensity = 0.05\nprobe.sky_intensity = 0.05\nsky.intensity = 0.05\n", 0f), level);
        // Two pictures of the same sheet differ in a few pixels, so rows are compared.
        foreach (var row in new[] { 5, 60, Height - 10 })
        {
            output.WriteLine($"row {row}: {RowGreen(plain, row):F1}, at noon {RowGreen(clear, row):F1}, at night {RowGreen(night, row):F1}");
            Assert.Equal(RowGreen(plain, row), RowGreen(clear, row), 1.0);
            Assert.True(RowGreen(night, row) < 0.5 * RowGreen(plain, row));
        }
    }

    [Fact]
    public void SkyFogOfTheProfilesCoversTheSkyOfTheSheet()
    {
        using var gpu = GpuDevice.Create(null);
        var level = _camera with { Pitch = 0f };
        var none = RowGreen(Foggy(0f), 5);
        var half = RowGreen(Foggy(0.5f), 5);
        var full = RowGreen(Foggy(1f), 5);
        output.WriteLine($"sky {none:F1}, half in black fog {half:F1}, all of it {full:F1}");
        Assert.True(half < 0.9 * none && full < 0.5 * half);

        byte[] Foggy(float share)
        {
            var settings = Weather("clear", FormattableString.Invariant($"sky.fog = {share}\n"), 12f);
            settings.FogEnabled = true;
            settings.FogMax = 1f;
            settings.FogInscatterScale = 0f;
            settings.FogDensity = 0.2f;
            return Render(gpu, Field(), settings, level);
        }
    }

    private static RenderSettings Weather(string weather, string profile, float hour)
    {
        var settings = Settings(1);
        settings.Atmosphere = new AtmosphereSet([AtmosphereFile.Parse(profile, weather, weather)]);
        settings.DayHour = hour;
        return settings;
    }

    private static double MeanGreen(byte[] pixels) => Enumerable.Range(0, Height).Average(row => RowGreen(pixels, row));

    private static double RowGreen(byte[] pixels, int row) => Enumerable.Range(0, Width).Average(x => (double)pixels[(row * Width + x) * 4 + 1]);

    // Pixels in a color that no other blade has.
    private static int Magenta(byte[] pixels)
    {
        var count = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] > pixels[i + 1] + 40 && pixels[i + 2] > pixels[i + 1] + 40)
                count++;
        }
        return count;
    }

    // Mean difference of horizontal neighbors, green channel.
    private static double Contrast(byte[] pixels)
    {
        long sum = 0;
        for (var i = 4; i < pixels.Length; i += 4)
            sum += Math.Abs(pixels[i + 1] - pixels[i - 3]);
        return sum / (pixels.Length / 4.0);
    }

    // A lamp of 60 cd among the grass, 1.5 m above the ground; the camera stands at z = 6 and looks toward -z.
    private static string Lamp(float z, string more = "", string name = "lamp") => FormattableString.Invariant($"entity.{name}.transform.position = -1.5 1.9 {z}\nentity.{name}.light.type = point\nentity.{name}.light.intensity = 60\nentity.{name}.light.range = 12\n{more}");

    private static RenderSettings Lights(string more = "")
    {
        var settings = Settings(1);
        settings.Sheet.Debug = GrassSheetDebug.Lights;
        GrassSheetParamsTests.Apply(settings.Sheet, more);
        return settings;
    }

    // The debug view holds linear numbers; the picture has the sRGB curve on them.
    private static double Linear(byte[] pixels, int channel, int fromRow, int toRow) => Enumerable.Range(fromRow * Width, (toRow - fromRow) * Width).Average(i => Math.Pow(pixels[i * 4 + channel] / 255.0, 2.2));

    private static double Mean(byte[] pixels, int channel, int fromRow = 0, int toRow = Height) => Enumerable.Range(fromRow, toRow - fromRow).Average(row => Enumerable.Range(0, Width).Average(x => (double)pixels[(row * Width + x) * 4 + channel]));

    // Two pictures of the same sheet differ in a few pixels (docs/草浪.md): the share of those that differ.
    private static double Differing(byte[] a, byte[] b)
    {
        var count = 0;
        for (var i = 0; i < a.Length; i += 4)
        {
            if (Math.Abs(a[i] - b[i]) > 2 || Math.Abs(a[i + 1] - b[i + 1]) > 2 || Math.Abs(a[i + 2] - b[i + 2]) > 2)
                count++;
        }
        return count / (a.Length / 4.0);
    }

    [Fact]
    public void ALampLightsTheGrassInFrontOfItAndShinesThroughItFromBehind()
    {
        using var gpu = GpuDevice.Create(null);
        // The rows between the two lamps: one shines on them from the camera's side, the other from behind.
        var front = Render(gpu, Field(more: Lamp(4f)), Lights());
        var behind = Render(gpu, Field(more: Lamp(-3f)), Lights());
        var none = Render(gpu, Field(), Lights());
        var (from, to) = (70, 130);
        output.WriteLine($"front / through: lamp before {Linear(front, 0, from, to):F3} / {Linear(front, 1, from, to):F3}, behind {Linear(behind, 0, from, to):F3} / {Linear(behind, 1, from, to):F3}, none {Linear(none, 0, from, to):F3} / {Linear(none, 1, from, to):F3}");
        Assert.True(Linear(front, 0, from, to) > 2 * Linear(front, 1, from, to));
        Assert.True(Linear(behind, 1, from, to) > 1.2 * Linear(behind, 0, from, to));
        Assert.True(Linear(none, 1, from, to) < 0.05 * Linear(behind, 1, from, to));
        // sheet.transmission = 0 leaves the front side and nothing else.
        var opaque = Render(gpu, Field(more: Lamp(-3f)), Lights("sheet.transmission = 0\n"));
        Assert.True(Linear(opaque, 1, from, to) < 0.05 * Linear(behind, 1, from, to), $"through {Linear(opaque, 1, from, to):F3}");
        Assert.Equal(Linear(behind, 0, from, to), Linear(opaque, 0, from, to), 0.01);
    }

    [Fact]
    public void AWallKeepsTheLampOffTheGrass()
    {
        using var gpu = GpuDevice.Create(null);
        const string wall = "entity.wall.transform.position = 0 1 -2.4\nentity.wall.box.size = 40 4 0.1\n";
        var spot = Lamp(-5f, "entity.lamp.transform.rotation = -10 180 0\n").Replace("= point", "= spot") + "entity.lamp.light.outer_cone = 60\nentity.lamp.light.inner_cone = 50\n";
        foreach (var lamp in new[] { Lamp(-3f), spot })
        {
            var open = Render(gpu, Field(more: lamp), Lights());
            var walled = Render(gpu, Field(more: lamp + wall), Lights());
            // Everything below the wall's foot is on the camera's side of it.
            var (from, to) = (100, Height);
            output.WriteLine($"through {Mean(open, 1, from, to):F2}, behind a wall {Mean(walled, 1, from, to):F2}");
            Assert.True(Mean(open, 1, from, to) > 5);
            Assert.True(Mean(walled, 1, from, to) < 0.05 * Mean(open, 1, from, to));
            Assert.True(Mean(walled, 0, from, to) < 0.05 * Mean(open, 0, from, to));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ALampThatReachesNoGrassChangesNothing(int msaa)
    {
        using var gpu = GpuDevice.Create(null);
        var settings = Settings(msaa);
        var plain = Render(gpu, Field(), settings);
        var noise = Differing(plain, Render(gpu, Field(), settings));
        var far = Differing(plain, Render(gpu, Field(more: Lamp(-3f).Replace("-1.5 1.9", "0 60")), settings));
        var off = Differing(plain, Render(gpu, Field(more: Lamp(-3f).Replace("intensity = 60", "intensity = 0")), settings));
        output.WriteLine($"differing pixels: twice the same {noise:P3}, lamp out of reach {far:P3}, lamp off {off:P3}");
        Assert.True(far < 0.002 && off < 0.002);
    }

    [Fact]
    public void AtNightALampBrightensTheGrassAndItsTintDyesIt()
    {
        using var gpu = GpuDevice.Create(null);
        const string night = "sun.intensity = 0.05\nprobe.sky_intensity = 0.05\nsky.intensity = 0.05\n";
        var dark = Render(gpu, Field(), Weather("night", night, 0f));
        var lit = Render(gpu, Field(more: Lamp(-3f)), Weather("night", night, 0f));
        var red = Lamp(-3f, "entity.lamp.light.color = 1 0.05 0.05\nentity.lamp.light.intensity = 200\n").Replace("entity.lamp.light.intensity = 60\n", "");
        var undyed = Render(gpu, Field(more: red), Weather("night", night, 0f));
        var dyed = Render(gpu, Field(more: red + "entity.lamp.light.tint = 0.3\n"), Weather("night", night, 0f));
        output.WriteLine($"green {Mean(dark, 1, 60):F1} -> {Mean(lit, 1, 60):F1}; red {Mean(undyed, 0, 60):F1} -> {Mean(dyed, 0, 60):F1} with tint");
        Assert.True(Mean(lit, 1, 60) > 1.3 * Mean(dark, 1, 60));
        // Without tint the light only moves the grass along its own ramps: it stays green.
        Assert.True(Mean(undyed, 1, 60) > Mean(undyed, 0, 60));
        Assert.True(Mean(dyed, 0, 60) > Mean(undyed, 0, 60) + 5);
    }

    [Fact]
    public void TheClusterGridChangesNothingOfTheLampsOnTheGrass()
    {
        using var gpu = GpuDevice.Create(null);
        var lamps = Lamp(-3f) + Lamp(3f, "entity.near.light.range = 3\n", "near").Replace("entity.near.light.range = 12\n", "") + Lamp(-20f, "", "far");
        var settings = Settings();
        var clustered = Render(gpu, Field(more: lamps), settings);
        settings.ClusterEnabled = false;
        var walked = Render(gpu, Field(more: lamps), settings);
        var share = Differing(clustered, walked);
        output.WriteLine($"differing pixels {share:P3}");
        Assert.True(share < 0.002);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ASteadyFrameAllocatesNothing(int msaa)
    {
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, Field(more: Lamp(-3f)), target.Format, TextWriter.Null);
        var settings = Settings(msaa, true);
        settings.FogEnabled = true;
        settings.Rain.Enabled = true;
        settings.Rain.State = new RainState(0.5f, 1f, 1f, 0f);
        settings.Atmosphere = new AtmosphereSet([AtmosphereFile.Parse("sky.row = grey\nsky.fog = 0.5\nsun.intensity = 0.1\n", "rain", "rain")]);
        GrassSheetParamsTests.Apply(settings.Sheet, "sheet.rain = 1\nsheet.lit_row = grey\nsheet.shadow_row = grey 0 0.5\nsheet.sunlit_row = grey\n");
        for (var i = 0; i < 30; i++)
            renderer.Render(target, _camera, settings, null);
        WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        var perFrame = ManagedAllocation.PerFrame(60, _ =>
        {
            renderer.Render(target, _camera, settings, null);
            WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        });
        Assert.Equal(0, gpu.ErrorCount);
        Assert.Equal(0.0, perFrame);
    }
}
