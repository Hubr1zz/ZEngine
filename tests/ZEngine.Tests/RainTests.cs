using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Tests;

/// <summary>Rain wetness (docs/雨淋潮湿.md): weather integration and state, rain map, puddle potential, eaves, materials, keys.</summary>
public sealed class RainTests
{
    private static readonly InputLayout _layout = new([new InputAction(WeatherActions.Rain, InputKind.Axis)]);
    private static readonly WorldModuleRegistry _modules = new WorldModuleRegistry().RegisterEngineModules();

    private static World NewWorld(ulong seed, WeatherRates? rates = null)
    {
        var world = new World(seed, FixedTimestep.DefaultTickRate, _layout);
        world.AddModule(new WeatherField { Rates = rates ?? WeatherRates.Default });
        return world;
    }

    private static Weather WeatherOf(World world) => world.Get<WeatherField>()!.Weather;

    private static World Import(string text) => World.ImportState(text, _layout, _modules);

    private static World RunRain(World world, float target, int ticks)
    {
        var input = InputFrame.Neutral(world.Layout);
        if (world.Layout.IndexOf(WeatherActions.Rain) >= 0)
            input = input.WithAxis(WeatherActions.Rain, target);
        for (var i = 0; i < ticks; i++)
            world.Step(input);
        return world;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FallingRainCoversTheMapOrFollowsTheCamera(bool follow)
    {
        var scene = new Scene("test");
        var settings = new RainSettings { Enabled = true, FallType = "rain", DripType = "", FallFollow = follow };
        var map = RainMap.Build(scene, settings);
        var particles = RainScene.AddEmitters(new ParticleScene { Types = new Dictionary<string, ParticleType>(), Emitters = [] }, map, settings, Path.Combine(TestRepo.Root, "testbed/assets/particles"));
        var fall = Assert.Single(particles.Emitters);
        Assert.Equal(RainScene.FallName, fall.Name);
        Assert.Equal(follow, fall.Floor == ParticleEmitter.RainMapFloor);
    }

    [Fact]
    public void RainWetsSurfaceBeforePuddlesAndDryingTakesLonger()
    {
        using var world = RunRain(NewWorld(1), 1f, 60 * 20);
        var wet = WeatherOf(world);
        Assert.True(wet.Rain > 0.95f);
        Assert.InRange(wet.Surface, 0.5f, 0.75f);
        Assert.True(wet.Puddle < wet.Surface, "puddles fill later than the surface");
        Assert.Equal(0f, wet.DrySecondsElapsed);
        RunRain(world, 1f, 60 * 100);
        var soaked = WeatherOf(world);
        Assert.True(soaked.Puddle > 0.5f);
        RunRain(world, 0f, 60 * 120);
        var dried = WeatherOf(world);
        Assert.True(dried.Rain < Weather.RainThreshold);
        Assert.True(dried.Surface < soaked.Surface * 0.5f);
        Assert.True(dried.Puddle / soaked.Puddle > dried.Surface / soaked.Surface, "puddles dry slower");
        Assert.InRange(dried.DrySecondsElapsed, 100f, 120f);
    }

    [Fact]
    public void WeatherIsInStateAndRoundTrips()
    {
        using var world = RunRain(NewWorld(5), 0.7f, 600);
        var text = world.ExportState();
        Assert.Contains("weather.surface = ", text);
        Assert.Contains($"world.modules = {WeatherField.ModuleId}", text);
        using var copy = Import(text);
        Assert.Equal(text, copy.ExportState());
        Assert.Equal(WeatherOf(world), WeatherOf(copy));
        Assert.Throws<FormatException>(() => Import(text.Replace("weather.puddle", "weather.lake", StringComparison.Ordinal)));
    }

    [Fact]
    public void WeatherRatesComeFromTheGlobalFileAndTravelInTheState()
    {
        var path = Path.Combine(RepoRoot(), "src", "ZEngine.Runtime", "Defaults", "weather.params");
        Assert.Equal(WeatherRates.Default, WeatherRates.Load(path));
        var fast = WeatherRates.Read(Parse("weather.rates.dry_seconds = 10\n"));
        Assert.Equal(10f, fast.DrySeconds);
        using var world = NewWorld(3, fast);
        RunRain(world, 1f, 600);
        using var copy = Import(world.ExportState());
        Assert.Equal(fast, copy.Get<WeatherField>()!.Rates);
        RunRain(world, 0f, 3600);
        using var slow = RunRain(NewWorld(3), 1f, 600);
        RunRain(slow, 0f, 3600);
        Assert.True(WeatherOf(world).Surface < WeatherOf(slow).Surface, "a shorter dry time dries faster");
    }

    [Fact]
    public void WithoutTheRainActionTheWeatherStaysDry()
    {
        var layout = new InputLayout([new InputAction("test.other", InputKind.Axis)]);
        using var world = new World(9, FixedTimestep.DefaultTickRate, layout);
        world.AddModule(new WeatherField());
        RunRain(world, 1f, 600);
        Assert.Equal(default, WeatherOf(world) with { DrySecondsElapsed = 0f });
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "ZEngine.slnx")))
            dir = dir.Parent;
        return dir!.FullName;
    }

    private static void AddBox(List<(Vector3, Vector3, Vector3)> triangles, Vector3 min, Vector3 max)
    {
        var mesh = BuiltinScenes.Box("b", min, max);
        for (var i = 0; i < mesh.Indices.Length; i += 3)
            triangles.Add((V(mesh, mesh.Indices[i]), V(mesh, mesh.Indices[i + 1]), V(mesh, mesh.Indices[i + 2])));
    }

    private static Vector3 V(Mesh mesh, uint index)
    {
        var o = (int)index * Mesh.FloatsPerVertex;
        return new Vector3(mesh.Vertices[o], mesh.Vertices[o + 1], mesh.Vertices[o + 2]);
    }

    /// <summary>10 m ground at y = 0 and a 2 m roof slab at y = 3 over the origin.</summary>
    private static List<(Vector3, Vector3, Vector3)> Yard()
    {
        var triangles = new List<(Vector3, Vector3, Vector3)>();
        AddBox(triangles, new Vector3(-5f, -0.2f, -5f), new Vector3(5f, 0f, 5f));
        AddBox(triangles, new Vector3(-1f, 3f, -1f), new Vector3(1f, 3.2f, 1f));
        return triangles;
    }

    [Fact]
    public void RoofSheltersTheGroundUnderIt()
    {
        var map = RainMap.Build(Yard(), new RainSettings());
        Assert.False(map.IsExposed(new Vector3(0f, 0f, 0f), 0.15f));
        Assert.True(map.IsExposed(new Vector3(3f, 0f, 0f), 0.15f));
        Assert.True(map.IsExposed(new Vector3(0f, 3.2f, 0f), 0.15f), "the roof top itself is in the rain");
        Assert.Equal(3.2f, map.HeightAt(new Vector3(0.5f, 0f, 0.5f)), 3);
        Assert.Equal(RainMap.Empty, map.HeightAt(new Vector3(100f, 0f, 0f)));
    }

    [Fact]
    public void TiltMovesTheDryPatch()
    {
        var settings = RainSettings.Read(Parse("rain.tilt = 0.5 0\n"));
        var map = RainMap.Build(Yard(), settings);
        // Rain drifting +x by 0.5 m per metre: the roof at y = 3.2 shades ground 1.6 m further +x.
        Assert.False(map.IsExposed(new Vector3(2f, 0f, 0f), 0.15f));
        Assert.True(map.IsExposed(new Vector3(-0.8f, 0f, 0f), 0.15f));
    }

    [Fact]
    public void PotentialIsHigherInALowSpotAndFollowsTheMask()
    {
        var triangles = new List<(Vector3, Vector3, Vector3)>();
        AddBox(triangles, new Vector3(-5f, -0.2f, -5f), new Vector3(-0.5f, 0f, 5f));
        AddBox(triangles, new Vector3(0.5f, -0.2f, -5f), new Vector3(5f, 0f, 5f));
        AddBox(triangles, new Vector3(-0.5f, -0.2f, -5f), new Vector3(0.5f, -0.03f, 5f));
        var settings = new RainSettings { PuddleMasks = [new Vector4(3f, 0f, 1f, -1f)] };
        var map = RainMap.Build(triangles, settings);
        var low = map.PotentialAt(new Vector3(0f, -0.03f, 0f));
        var flat = map.PotentialAt(new Vector3(-3f, 0f, 0f));
        Assert.True(low > flat, $"low {low} vs flat {flat}");
        Assert.Equal(settings.PuddleFlat, flat, 2);
        Assert.Equal(0f, map.PotentialAt(new Vector3(3f, 0f, 0f)));
    }

    [Fact]
    public void EavesRunAlongTheRoofEdgeButNotTheOuterRim()
    {
        var map = RainMap.Build(Yard(), new RainSettings());
        Assert.NotEmpty(map.Eaves);
        foreach (var eave in map.Eaves)
        {
            var mid = (eave.A + eave.B) * 0.5f;
            Assert.InRange(mid.Y, 3f, 3.2f);
            Assert.InRange(MathF.Max(MathF.Abs(mid.X), MathF.Abs(mid.Z)), 1f, 1.2f);
        }
        Assert.Equal(8f, map.Eaves.Sum(e => e.Length), 0.5f);
    }

    [Fact]
    public void MaterialsRainDryIsOptionalAndWrittenOnlyWhenSet()
    {
        const string text = "# x\nmaterial.M.a = 0\nmaterial.M.avg_color = 808080\nmaterial.M.emissive = 0\nmaterial.M.emissive_color = 808080\nmaterial.M.emissive_kind = lamp\nmaterial.M.row = r\nmaterial.M.row2 = none\nmaterial.M.row2_weight = 0\nmaterial.M.shading = palette\nmaterial.M.t = 0\n";
        var entry = Assert.Single(MaterialsFile.Parse(text, "old.materials"));
        Assert.Equal(1f, entry.RainDry);
        Assert.DoesNotContain("rain_dry", MaterialsFile.Write([entry]));
        var slow = Assert.Single(MaterialsFile.Parse(text + "material.M.rain_dry = 0.5\n", "new.materials"));
        Assert.Equal(0.5f, slow.RainDry);
        Assert.Contains("material.M.rain_dry = 0.5", MaterialsFile.Write([slow]));
        Assert.Throws<FormatException>(() => MaterialsFile.Parse(text + "material.M.rain_dry = 0\n", "bad.materials"));
    }

    [Fact]
    public void RainKeysParseAndRejectBadValues()
    {
        var settings = RainSettings.Read(Parse("rain.enabled = 1\nrain.state = 1 0.5 0.25 3\nrain.drops = 0.3 0.01\n"));
        Assert.True(settings.Enabled);
        Assert.Equal(new RainState(1f, 0.5f, 0.25f, 3f), settings.State);
        Assert.Equal(0.3f, settings.DropDensity);
        Assert.Throws<FormatException>(() => RainSettings.Read(Parse("rain.state = 1 2\n")));
        Assert.False(RainSettings.Read(ParamFile.Empty).Enabled);
    }

    private static ParamFile Parse(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        return file;
    }
}
