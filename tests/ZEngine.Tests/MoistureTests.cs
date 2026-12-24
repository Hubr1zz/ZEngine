using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>The shared moisture field (<see cref="MoistureData"/>): one bake read by the material mask, the wetness and the dressing density.</summary>
public sealed class MoistureTests
{
    private const string FieldKeys = "moisture.base = 0\nmoisture.height = 0 4 1 1\nmoisture.bounds = -8 0 -8 8 4 8\nmoisture.resolution = 32 8 32\n";

    private const string Source = "entity.damp.transform.position = -4 0 0\nentity.damp.transform.rotation = 0 0 0\nentity.damp.transform.scale = 1 1 1\nentity.damp.moisture_source.delta = 1\nentity.damp.moisture_source.end = 1 0 0\nentity.damp.moisture_source.normal = 0 1 0\nentity.damp.moisture_source.radius = 2\nentity.damp.moisture_source.shape = point\n";

    private static ParamFile Params(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        return file;
    }

    private static Decal DecalAt(string name, Vector3 position, Vector2 gate) => new(name, Matrix4x4.CreateTranslation(position), Vector4.One, new Vector4(0.8f, 0f, 0f, 0.4f), new Vector4(0.2f, 0f, 0f, 0f), gate);

    [Fact]
    public void FieldBakesWithoutWeatheringAndSamplesLikeTheFormula()
    {
        var scene = TestScenes.Empty(Source);
        var log = new StringWriter();
        Assert.True(MoistureData.ApplyIfPresent(scene, Params(FieldKeys), log));
        Assert.Null(scene.Weathering);
        var data = scene.Moisture!;
        Assert.Equal((32, 8, 32), (data.Width, data.Height, data.Depth));
        Assert.Contains("32x8x32 from 1 sources", log.ToString());
        var field = MoistureField.Read(Params(FieldKeys), scene.Source)!;
        // 0.5 m texels against a 2 m source: linear interpolation stays within a few percent of the formula.
        foreach (var p in new[] { new Vector3(-4f, 0.3f, 0f), new Vector3(-3f, 1f, 0.7f), new Vector3(-1.5f, 0.2f, -1f), new Vector3(5f, 2f, 5f) })
            Assert.InRange(data.Sample(p), field.Evaluate(p) - 0.06f, field.Evaluate(p) + 0.06f);
        // Outside the bounds the edge value holds (clamp, like the GPU sampler).
        Assert.Equal(data.Sample(new Vector3(-7.9f, 0.1f, 0f)), data.Sample(new Vector3(-30f, -5f, 0f)), 2);
        Assert.False(MoistureData.ApplyIfPresent(TestScenes.Empty(Source), Params("fog.density = 0\n"), TextWriter.Null));
    }

    [Fact]
    public void SampleIsTrilinearBetweenTexelCenters()
    {
        var data = new MoistureData([0, 255, 0, 255, 0, 255, 0, 255], 2, 2, 2, Vector3.Zero, new Vector3(4f, 4f, 4f));
        Assert.Equal(0f, data.Sample(new Vector3(1f, 2f, 2f)));
        Assert.Equal(1f, data.Sample(new Vector3(3f, 2f, 2f)));
        Assert.Equal(0.5f, data.Sample(new Vector3(2f, 1f, 3f)), 5);
        Assert.Equal(0.25f, data.Sample(new Vector3(1.5f, 2f, 2f)), 5);
        Assert.Equal(0f, data.Sample(new Vector3(0.2f, 2f, 2f)));
    }

    [Fact]
    public void GateFactorRampsAndInverts()
    {
        Assert.Equal(0f, MoistureData.GateFactor(new Vector2(0.2f, 0.6f), 0.1f));
        Assert.Equal(0.5f, MoistureData.GateFactor(new Vector2(0.2f, 0.6f), 0.4f), 5);
        Assert.Equal(1f, MoistureData.GateFactor(new Vector2(0.2f, 0.6f), 0.9f));
        // lo above hi: a group for dry places.
        Assert.Equal(1f, MoistureData.GateFactor(new Vector2(0.6f, 0.2f), 0.1f));
        Assert.Equal(0f, MoistureData.GateFactor(new Vector2(0.6f, 0.2f), 0.9f));
    }

    [Fact]
    public void GatesThinFoliageAndFadeDecalsByTheField()
    {
        // Wet on the -x side, dry on the +x side.
        var data = new MoistureData([255, 0, 255, 0, 255, 0, 255, 0], 2, 2, 2, new Vector3(-4f, 0f, -4f), new Vector3(4f, 4f, 4f));
        var scene = new Scene("gates");
        var gate = new Vector2(0.2f, 0.8f);
        for (var i = 0; i < 12; i++)
            scene.DrawInstances.Add(new GpuDrawInstance { Width = i });
        // Entries of 3 instances: ungated, wet, dry, half (pick below / above the factor 0.5).
        scene.FoliageGates.Add(new FoliageGate(3, 3, new Vector3(-3f, 1f, 0f), gate, 0.99f));
        scene.FoliageGates.Add(new FoliageGate(6, 3, new Vector3(3f, 1f, 0f), gate, 0.01f));
        scene.FoliageGates.Add(new FoliageGate(9, 2, new Vector3(0f, 1f, 0f), gate, 0.4f));
        scene.FoliageGates.Add(new FoliageGate(11, 1, new Vector3(0f, 1f, 0f), gate, 0.6f));
        scene.Decals.Add(DecalAt("plain", new Vector3(3f, 1f, 0f), default));
        scene.Decals.Add(DecalAt("wet", new Vector3(-3f, 1f, 0f), gate));
        scene.Decals.Add(DecalAt("half", new Vector3(0f, 1f, 0f), gate));
        scene.Decals.Add(DecalAt("dry", new Vector3(3f, 1f, 0f), gate));
        scene.Decals.Add(DecalAt("dry_loving", new Vector3(3f, 1f, 0f), new Vector2(0.8f, 0.2f)));

        Assert.Equal((2, 1, 1), data.ApplyGates(scene));
        Assert.Equal([0f, 1f, 2f, 3f, 4f, 5f, 9f, 10f], scene.DrawInstances.Select(instance => instance.Width));
        Assert.Empty(scene.FoliageGates);
        Assert.Equal(["plain", "wet", "half", "dry_loving"], scene.Decals.Select(decal => decal.Name));
        Assert.Equal(0.8f, scene.Decals[1].Weights.X);
        Assert.Equal(0.4f, scene.Decals[2].Weights.X, 4);
        Assert.Equal(0.1f, scene.Decals[2].CoreWeights.X, 4);
        Assert.Equal(0.2f, scene.Decals[2].Weights.W, 4);
        Assert.Equal(0.8f, scene.Decals[3].Weights.X);
        Assert.All(scene.Decals, decal => Assert.Equal(default, decal.Gate));
        // A second pass has nothing left to do.
        Assert.Equal((0, 0, 0), data.ApplyGates(scene));
    }

    /// <summary>a2_shaft: the committed gates sit below the moisture of everything placed, so its picture stays; a dried field thins it.</summary>
    [Fact]
    public void ShaftGatesKeepTheCommittedDressingAndFollowTheField()
    {
        var palette = PaletteFile.Load(Path.Combine(TestRepo.Root, "testbed/assets/palettes/a2_shaft.open.palette"));
        var paramsText = File.ReadAllText(Path.Combine(TestRepo.Root, "testbed/assets/a2_shaft.params"));
        (Scene Scene, string Log) Load(string text)
        {
            var scene = TestScenes.Load("testbed/assets/a2_shaft.scene");
            Assert.NotNull(DressingFile.ApplyIfPresent(scene, Path.Combine(TestRepo.Root, "testbed/assets/a2_shaft.scene"), palette, TextWriter.Null));
            Assert.NotEmpty(scene.FoliageGates);
            Assert.Contains(scene.Decals, decal => decal.Gate != default);
            Assert.Contains(scene.Decals, decal => decal.Gate == default);
            var log = new StringWriter();
            Assert.True(MoistureData.ApplyIfPresent(scene, Params(text), log));
            return (scene, log.ToString());
        }
        var (committed, committedLog) = Load(paramsText);
        Assert.Contains("gates removed 0 foliage entries and 0 decals, faded 0 decals", committedLog);
        var (dried, _) = Load(paramsText.Replace("moisture.height = 0 20 0.7 1", "moisture.height = 0 20 0.15 0.15"));
        Assert.True(dried.DrawInstances.Count < committed.DrawInstances.Count);
        Assert.True(dried.Decals.Count < committed.Decals.Count);
        // Ungated groups (rust on brackets) stay whatever the field says.
        Assert.Equal(committed.Decals.Count(decal => decal.Name.StartsWith("decal.rust_", StringComparison.Ordinal)), dried.Decals.Count(decal => decal.Name.StartsWith("decal.rust_", StringComparison.Ordinal)));
    }

    [Fact]
    public void GatesWithoutAFieldThinNothingAndSayWhy()
    {
        var scene = TestScenes.Empty(Source);
        scene.Decals.Add(DecalAt("gated", Vector3.Zero, new Vector2(0.2f, 0.8f)));
        var log = new StringWriter();
        Assert.False(MoistureData.ApplyIfPresent(scene, Params("fog.density = 0\n"), log));
        Assert.Single(scene.Decals);
        Assert.Contains("no moisture.* keys", log.ToString());
    }

    [Fact]
    public void BadGateIsAnErrorNamingTheKey()
    {
        var palette = PaletteFile.Load(Path.Combine(TestRepo.Root, "testbed/assets/palettes/a2_shaft.open.palette"));
        var path = Path.Combine(TestRepo.Root, "testbed/assets/a2_shaft.dressing");
        var text = File.ReadAllText(path);
        var error = Assert.Throws<FormatException>(() => DressingFile.Apply(new Scene("bad"), text.Replace("moisture.decal.leak = 0.35 0.7", "moisture.decal.leak = 0.5 0.5"), path, palette));
        Assert.Contains("moisture.decal.leak", error.Message);
        Assert.Throws<FormatException>(() => DressingFile.Apply(new Scene("bad"), text.Replace("moisture.decal.leak = 0.35 0.7", "moisture.decal.leak = 0.5"), path, palette));
    }

    [Fact]
    public void WeatheringUsesTheSceneField()
    {
        var palette = PaletteFile.Load(Path.Combine(TestRepo.Root, "testbed/assets/palettes/a2_shaft.open.palette"));
        var file = ParamFile.Load(Path.Combine(TestRepo.Root, "testbed/assets/a2_shaft.params"));
        var scene = TestScenes.Load("testbed/assets/a2_shaft.scene");
        Assert.True(MoistureData.ApplyIfPresent(scene, file, TextWriter.Null));
        var field = scene.Moisture;
        // Only the material amounts of the mask need the scene's materials; drop those keys.
        var keys = string.Concat(file.Keys.Where(key => !key.StartsWith("weathering.material.", StringComparison.Ordinal)).Select(key => $"{key} = {Value(file, key)}\n"));
        Assert.True(Weathering.ApplyIfPresent(scene, Params(keys), palette, TextWriter.Null));
        Assert.Same(field, scene.Moisture);
        Assert.Equal(1u, scene.Weathering!.Uniform.Enabled);
    }

    [Fact]
    public void RainKeysParseAndClamp()
    {
        var settings = new RenderSettings();
        Assert.Equal(0f, settings.Rain.MoistureWet);
        Assert.Equal(1f, settings.Rain.MoistureDry);
        settings.Apply(Params("rain.moisture_wet = 0.7 0.3 0.8\nrain.moisture_dry = 0.4\ndebug.view = moisture\n"));
        Assert.Equal((0.7f, 0.3f, 0.8f, 0.4f), (settings.Rain.MoistureWet, settings.Rain.MoistureWetLow, settings.Rain.MoistureWetHigh, settings.Rain.MoistureDry));
        Assert.Equal(DebugView.Moisture, settings.DebugView);
        settings.Apply(Params("rain.moisture_wet = 3 0.6 0.2\nrain.moisture_dry = 0\n"));
        Assert.Equal(1f, settings.Rain.MoistureWet);
        Assert.True(settings.Rain.MoistureWetHigh > settings.Rain.MoistureWetLow);
        Assert.Equal(0.05f, settings.Rain.MoistureDry);
    }

    /// <summary>The params file of the rain scene writes the field keys and both look keys (P1: all values written).</summary>
    [Fact]
    public void RainyardWritesEveryMoistureKey()
    {
        var file = ParamFile.Load(Path.Combine(TestRepo.Root, "testbed/assets/rainyard.params"));
        foreach (var key in new[] { "rain.moisture_wet", "rain.moisture_dry", "moisture.base", "moisture.height", "moisture.bounds", "moisture.resolution" })
            Assert.True(file.TryGetString(key, out _), $"rainyard.params lacks {key}");
    }

    private static string Value(ParamFile file, string key)
    {
        Assert.True(file.TryGetString(key, out var value));
        return value;
    }
}

/// <summary>The moisture field through the real lighting pass (needs a GPU adapter).</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class MoistureGpuTests
{
    private const int Width = 320;
    private const int Height = 180;

    /// <summary>A lit floor seen from above; the field is wet on the -x half (left of the picture or right, the test finds out) and dry on the other.</summary>
    private static Scene Floor(bool field, bool rain)
    {
        var scene = new Scene("moisturefloor");
        var material = scene.DefaultMaterialIndex();
        scene.Meshes.Add(BuiltinScenes.Box("ground", new Vector3(-50f, -0.1f, -50f), new Vector3(50f, 0f, 50f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(0.8f, 0.8f, 0.8f, 1f), material));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(0.3f, -1f, 0.2f)), Vector3.One, 3f, 0f, 0f, 0f));
        if (field)
            scene.Moisture = new MoistureData([255, 0, 255, 0, 255, 0, 255, 0], 2, 2, 2, new Vector3(-4f, -1f, -4f), new Vector3(4f, 1f, 4f));
        if (rain)
            scene.Rain = RainMap.Build(scene, new RainSettings { Enabled = true });
        return scene;
    }

    private static CameraPose Down => new(new Vector3(0f, 6f, 0f), 0f, -MathF.PI / 2f + 0.01f);

    private static RenderSettings Settings(Action<RenderSettings>? change = null)
    {
        var settings = new RenderSettings { BloomEnabled = false, TaaEnabled = false };
        change?.Invoke(settings);
        return settings;
    }

    /// <summary>Mean red of a 20 px square around the world point on the floor.</summary>
    private static float Mean(HeadlessResult result, HeadlessResult mask, bool wet)
    {
        var sum = 0f;
        var count = 0;
        for (var y = 40; y < Height - 40; y += 3)
        {
            for (var x = 20; x < Width - 20; x += 3)
            {
                var m = mask.Pixels[(y * Width + x) * 4];
                if ((wet && m < 250) || (!wet && m > 5))
                    continue;
                sum += result.Pixels[(y * Width + x) * 4];
                count++;
            }
        }
        Assert.True(count > 50, "the mask view has too few clearly wet / dry pixels");
        return sum / count;
    }

    [Fact]
    public void DebugViewShowsTheFieldAndWetnessDarkensOnlyTheDampHalf()
    {
        var mask = Headless.Render(Floor(true, false), Width, Height, Settings(s => s.DebugView = DebugView.Moisture), Down);
        var plain = Headless.Render(Floor(false, false), Width, Height, Settings(), Down);
        var off = Headless.Render(Floor(true, false), Width, Height, Settings(), Down);
        var on = Headless.Render(Floor(true, false), Width, Height, Settings(s => s.Rain.MoistureWet = 1f), Down);
        Assert.Equal(0, mask.GpuErrors + plain.GpuErrors + off.GpuErrors + on.GpuErrors);
        // Both halves are in the view.
        Assert.Contains(mask.Pixels.Where((_, i) => i % 4 == 0), value => value > 250);
        Assert.Contains(mask.Pixels.Where((_, i) => i % 4 == 0), value => value < 5);
        // Strength 0: the field changes nothing.
        Assert.Equal(plain.Pixels, off.Pixels);
        Assert.True(Mean(on, mask, true) < Mean(off, mask, true) - 8f, $"damp half {Mean(on, mask, true)} vs {Mean(off, mask, true)}");
        Assert.InRange(Mean(on, mask, false), Mean(off, mask, false) - 0.5f, Mean(off, mask, false) + 0.5f);
        // No field: the debug view is black on the floor.
        var none = Headless.Render(Floor(false, false), Width, Height, Settings(s => s.DebugView = DebugView.Moisture), Down);
        Assert.Equal(0, none.Pixels[(Height / 2 * Width + Width / 2) * 4]);
    }

    [Fact]
    public void DampPlacesDryLaterAfterRain()
    {
        var mask = Headless.Render(Floor(true, false), Width, Height, Settings(s => s.DebugView = DebugView.Moisture), Down);
        void Drying(RenderSettings s, float factor)
        {
            s.Rain.Enabled = true;
            s.Rain.DropDensity = 0f;
            s.Rain.State = new RainState(0f, 0.3f, 0f, 60f);
            s.Rain.MoistureDry = factor;
        }
        var even = Headless.Render(Floor(true, true), Width, Height, Settings(s => Drying(s, 1f)), Down);
        var slow = Headless.Render(Floor(true, true), Width, Height, Settings(s => Drying(s, 0.3f)), Down);
        var noField = Headless.Render(Floor(false, true), Width, Height, Settings(s => Drying(s, 0.3f)), Down);
        Assert.Equal(0, even.GpuErrors + slow.GpuErrors + noField.GpuErrors);
        // Factor 1 is the scene without a field.
        Assert.Equal(noField.Pixels, even.Pixels);
        Assert.True(Mean(slow, mask, true) < Mean(even, mask, true) - 3f, $"damp half {Mean(slow, mask, true)} vs {Mean(even, mask, true)}");
        Assert.InRange(Mean(slow, mask, false), Mean(even, mask, false) - 0.5f, Mean(even, mask, false) + 0.5f);
    }
}
