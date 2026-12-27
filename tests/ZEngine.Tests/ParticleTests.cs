using System.Globalization;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>D23 particles: type text parsing, byte-stable WGSL codegen (snapshots), scene keys and the TAA reactive weight.</summary>
public sealed class ParticleTests
{
    /// <summary>Set to 1 to rewrite the snapshot files under tests/ZEngine.Tests/Snapshots instead of comparing.</summary>
    private const string UpdateVariable = "ZENGINE_UPDATE_SNAPSHOTS";

    private const string Minimal = """
        spawn = lifetime size
        spawn.lifetime.min = 1
        spawn.lifetime.max = 2
        spawn.size.min = 0.01
        spawn.size.max = 0.02
        update = gravity
        update.gravity.accel = 0 -9.81 0
        collide = depth
        collide.depth.thickness = 0.5
        collide.depth.response = bounce 0.3
        render = sprite light
        render.sprite.min_px = 1
        render.sprite.soft_depth = 0.1
        render.sprite.reactive = 0
        render.light.row = atmosphere
        render.light.brightness = 1
        render.light.phase_g = 0.5
        render.light.ambient = 0.1

        """;

    private static string TypesDirectory => Path.Combine(TestRepo.Root, "testbed", "assets", "particles");

    private static string SnapshotDirectory => Path.Combine(TestRepo.Root, "tests", "ZEngine.Tests", "Snapshots");

    private static ParticleType ParseMinimal(string text) => ParticleType.Parse("minimal", text.Replace("\r\n", "\n"), "minimal.particle", _ => null);

    [Fact]
    public void MinimalTypeParses()
    {
        var type = ParseMinimal(Minimal);
        Assert.Equal(2f, type.MaxLifetime);
        Assert.Equal(ParticleType.AtmosphereRow, type.LightRow);
        var depth = type.Find(ParticleStage.Collide, "depth")!.Param("response");
        Assert.Equal(ParticleResponse.Bounce, depth.Response);
        Assert.Equal(0.3f, depth.Restitution);
        Assert.Equal(new Vector3(0f, -9.81f, 0f), type.Find(ParticleStage.Update, "gravity")!.Param("accel").Vec3);
    }

    [Theory]
    [InlineData("update = gravity\n", "update = gravity warp\n", "unknown module 'warp'")]
    [InlineData("update = gravity\n", "update = gravity gravity\n", "listed twice")]
    [InlineData("update = gravity\n", "update = gravity wgsl:swirl\n", "swirl.wgsl")]
    [InlineData("collide = depth\n", "collide = depth wgsl:swirl\n", "only allowed in the update stage")]
    [InlineData("update.gravity.accel = 0 -9.81 0\n", "update.gravity.accel = 0 -9.81\n", "three numbers")]
    [InlineData("update.gravity.accel = 0 -9.81 0\n", "", "update.gravity.accel")]
    [InlineData("render.light.ambient = 0.1\n", "render.light.ambient = 0.1\nrender.light.extra = 1\n", "render.light.extra")]
    [InlineData("collide.depth.response = bounce 0.3\n", "collide.depth.response = explode\n", "'die', 'stick' or 'bounce")]
    [InlineData("render = sprite light\n", "render = sprite streak light\n", "exactly one shape module")]
    [InlineData("render = sprite light\n", "render = sprite\n", "light module")]
    [InlineData("spawn.lifetime.max = 2\n", "spawn.lifetime.max = 0.5\n", "spawn.lifetime")]
    [InlineData("spawn.lifetime.max = 2\n", "spawn.lifetime.max = 61\n", "spawn.lifetime")]
    public void BrokenTypeTextIsRejectedNamingTheKey(string original, string replacement, string expected)
    {
        var text = Minimal.Replace("\r\n", "\n");
        Assert.Contains(original, text);
        var error = Assert.Throws<FormatException>(() => ParseMinimal(text.Replace(original, replacement)));
        Assert.Contains(expected, error.Message);
        Assert.StartsWith("minimal.particle", error.Message);
    }

    [Fact]
    public void CustomModuleMustDefineItsFunction()
    {
        var text = Minimal.Replace("\r\n", "\n").Replace("update = gravity\n", "update = gravity wgsl:swirl\nupdate.swirl.speed = 2\n");
        var error = Assert.Throws<FormatException>(() => ParticleType.Parse("minimal", text, "minimal.particle", _ => "fn other() {}"));
        Assert.Contains("fn swirl(", error.Message);
        var type = ParticleType.Parse("minimal", text, "minimal.particle", _ => "fn swirl(p: ptr<function, Particle>, c: UpdateContext) {}");
        var swirl = type.Find(ParticleStage.Update, "swirl")!;
        Assert.True(swirl.IsCustom);
        Assert.Equal(2f, swirl.Param("speed").Float);
        Assert.Contains("const UPDATE_SWIRL_SPEED: f32 = 2.0;", ParticleCodegen.SimulationModules(type));
    }

    [Fact]
    public void HitListNamesTypesAndCounts()
    {
        var text = Minimal.Replace("\r\n", "\n") + "hit = spark\nhit.spark.count = 3\n";
        var spark = ParticleType.Parse("spark", Minimal.Replace("\r\n", "\n"), "spark.particle", _ => null);
        var type = ParticleType.Parse("minimal", text, "minimal.particle", _ => null, _ => spark);
        Assert.Equal(new ParticleHit(spark, 3), Assert.Single(type.Hits));
        Assert.Contains("const HIT_RECORDS: u32 = 8u;", ParticleCodegen.SimulationSource(type, 8));
        var onWater = ParticleType.Parse("minimal", text + "hit.spark.on = water\n", "minimal.particle", _ => null, _ => spark);
        Assert.Equal(new ParticleHit(spark, 3, HitSurface.Water), Assert.Single(onWater.Hits));

        void Rejects(string original, string replacement, Func<string, ParticleType?>? hitType, string expected)
        {
            var error = Assert.Throws<FormatException>(() => ParticleType.Parse("minimal", text.Replace(original, replacement), "minimal.particle", _ => null, hitType));
            Assert.Contains(expected, error.Message);
        }
        Rejects("count = 3", "count = 0", _ => spark, "hit.spark.count");
        Rejects("hit.spark.count = 3\n", "", _ => spark, "hit.spark.count");
        Rejects("hit.spark.count = 3\n", "hit.spark.count = 3\nhit.spark.on = air\n", _ => spark, "hit.spark.on");
        Rejects("hit = spark\n", "hit = spark spark\n", _ => spark, "listed twice");
        Rejects("collide = depth\ncollide.depth.thickness = 0.5\ncollide.depth.response = bounce 0.3\n", "", _ => spark, "no collide module");
        Rejects("spark", "spark", _ => null, "spark.particle");
        // A listed type is read without a function for its own list.
        Rejects("spark", "spark", null, "cannot have a list itself");
    }

    [Fact]
    public void DripsSplashAndRippleRainOnlySplashes()
    {
        // The ripple of a drip depends on what it falls on.
        var ripples = ParticleType.Load(Path.Combine(TypesDirectory, "drip" + ParticleType.Extension)).Hits.Skip(1).Select(h => h.On);
        Assert.Equal([HitSurface.Ground, HitSurface.Water], ripples);
        static string Hits(string name) => string.Join(' ', ParticleType.Load(Path.Combine(TypesDirectory, name + ParticleType.Extension)).Hits.Select(h => h.Type.Name));
        Assert.Equal("splash ripple ripple_water", Hits("drip"));
        Assert.Equal("splash", Hits("rain"));
        Assert.Equal("splash_storm", Hits("rain_storm"));
        Assert.Equal("", Hits("dust"));
    }

    [Theory]
    [InlineData("update = gravity\nupdate.gravity.accel = 0 -9.81 0\n", "lies still")]
    [InlineData("spawn = lifetime size cone\nspawn.cone.min = 1\nspawn.cone.max = 1\nspawn.cone.inner = 0\nspawn.cone.outer = 9\n", "lies still")]
    [InlineData("render.ring.width = 0\n", "render.ring.width")]
    public void RingLiesStillOnItsSurface(string change, string expected)
    {
        const string ring = "spawn = lifetime size\nspawn.lifetime.min = 1\nspawn.lifetime.max = 2\nspawn.size.min = 0.1\nspawn.size.max = 0.2\nrender = ring light\nrender.ring.width = 0.1\nrender.ring.min_px = 1\nrender.ring.soft_depth = 0.1\nrender.ring.reactive = 0\nrender.light.row = atmosphere\nrender.light.brightness = 1\nrender.light.phase_g = 0\nrender.light.ambient = 1\n";
        Assert.Contains("(*p).flags = PARTICLE_STUCK;", ParticleCodegen.SimulationModules(ParseMinimal(ring)));
        var replaced = change.Split('=')[0];
        var changed = string.Concat(ring.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(line => !line.StartsWith(replaced, StringComparison.Ordinal)).Select(line => line + "\n")) + change;
        Assert.Contains(expected, Assert.Throws<FormatException>(() => ParseMinimal(changed)).Message);
    }

    /// <summary>
    /// The generated module WGSL and draw constants of the shipped types match the checked-in snapshots byte for byte
    /// (D23 acceptance: same type text, same shader). Rewrite with ZENGINE_UPDATE_SNAPSHOTS=1 after an intended change.
    /// </summary>
    [Theory]
    [InlineData("drip")]
    [InlineData("dust")]
    public void GeneratedWgslMatchesSnapshot(string name)
    {
        var type = ParticleType.Load(Path.Combine(TypesDirectory, name + ParticleType.Extension));
        CompareSnapshot($"particle_{name}.modules.wgsl", ParticleCodegen.SimulationModules(type));
        CompareSnapshot($"particle_{name}.draw_constants.wgsl", ParticleCodegen.DrawConstants(type));
    }

    /// <summary>Codegen does not depend on the thread culture (decimal comma) or on repeated generation.</summary>
    [Fact]
    public void GeneratedWgslIsCultureIndependentAndStable()
    {
        var path = Path.Combine(TypesDirectory, "dust" + ParticleType.Extension);
        var reference = ParticleCodegen.SimulationSource(ParticleType.Load(path));
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal(reference, ParticleCodegen.SimulationSource(ParticleType.Load(path)));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
        Assert.DoesNotContain("\r", reference);
    }

    [Theory]
    [InlineData(1f, "1.0")]
    [InlineData(-0.5f, "-0.5")]
    [InlineData(0.033f, "0.033")]
    [InlineData(1e-7f, "1e-07")]
    [InlineData(250f, "250.0")]
    public void FloatLiteralsAreWgslFloats(float value, string expected) => Assert.Equal(expected, ParticleCodegen.Float(value));

    [Fact]
    public void SceneEntitiesBecomeEmittersWindsAndColliders()
    {
        var source = TestScenes.Empty("""
            entity.shaft_drips.transform.position = 13 19.3 -16
            entity.shaft_drips.emitter.type = testbed/assets/particles/drip.particle
            entity.shaft_drips.emitter.shape = box
            entity.shaft_drips.emitter.size = 12 0.6 10
            entity.shaft_drips.emitter.rate = 250
            entity.draft.transform.position = 0 1 0
            entity.draft.wind_volume.shape = sphere
            entity.draft.wind_volume.radius = 4
            entity.draft.wind_volume.velocity = 0.2 0 0
            entity.floor.transform.position = 0 -1.2 0
            entity.floor.particle_collider.shape = plane
            entity.floor.particle_collider.normal = 0 2 0

            """);
        var scene = ParticleScene.Read(source, Params("particle.enabled = 1\nparticle.types = particles\n"), 7, null)!;
        var emitter = Assert.Single(scene.Emitters);
        Assert.Equal("shaft_drips", emitter.Name);
        Assert.Equal(EmitterShape.Box, emitter.Shape);
        Assert.Equal(new Vector3(13f, 19.3f, -16f), emitter.A);
        Assert.Equal(new Vector3(6f, 0.3f, 5f), emitter.B);
        Assert.Equal(1000, scene.Capacity(emitter));
        var wind = Assert.Single(scene.Winds);
        Assert.Equal(WindShape.Sphere, wind.Shape);
        Assert.Equal(4f, wind.Extent.X);
        var collider = Assert.Single(scene.Colliders);
        Assert.Equal(ColliderKind.Plane, collider.Kind);
        Assert.Equal(Vector3.UnitY, collider.B);
        Assert.Equal("drip", Assert.Single(scene.Types).Key);
        var reseeded = new ParticleScene { Types = scene.Types, Emitters = scene.Emitters, Seed = 8 };
        Assert.NotEqual(scene.EmitterSeed(emitter), reseeded.EmitterSeed(emitter));
        // An emitter needs no line in the params.
        Assert.Single(ParticleScene.Read(source, Params("particle.types = particles\n"), 7, null)!.Emitters);
        Assert.Null(ParticleScene.Read(source, Params("particle.enabled = 0\n"), 7, null));
    }

    [Theory]
    [InlineData("type = testbed/assets/particles/drip.particle", "type = none", "entity.a")]
    [InlineData("rate = 1", "rate = 1000000", "exceed")]
    public void BrokenEmittersAreRejected(string original, string replacement, string expected)
    {
        const string text = "entity.a.emitter.type = testbed/assets/particles/drip.particle\nentity.a.emitter.rate = 1\n";
        var source = TestScenes.Empty(text.Replace(original, replacement));
        var error = Assert.Throws<FormatException>(() => ParticleScene.Read(source, Params("particle.enabled = 1\n"), 1, null));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void TwoTypeFilesOfTheSameNameAreRejected()
    {
        var root = Directory.CreateTempSubdirectory("zengine-particles-").FullName;
        try
        {
            foreach (var folder in new[] { "one", "two" })
            {
                Directory.CreateDirectory(Path.Combine(root, folder));
                File.Copy(Path.Combine(TypesDirectory, "splash" + ParticleType.Extension), Path.Combine(root, folder, "splash" + ParticleType.Extension));
            }
            var source = new Scene("test") { Source = TestScenes.Compose("entity.a.emitter.type = one/splash.particle\nentity.b.emitter.type = two/splash.particle\n"), AssetRoot = root };
            var error = Assert.Throws<FormatException>(() => ParticleScene.Read(source, Params("particle.enabled = 1\n"), 1, null));
            Assert.Contains("entity.b", error.Message);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DisabledOrAbsentParticlesGiveNoScene()
    {
        Assert.Null(ParticleScene.Read(new Scene("test"), ParamFile.Empty, 1, null));
        Assert.Null(ParticleScene.Read(new Scene("test"), Params("particle.enabled = 0\n"), 1, null));
        Assert.Null(ParticleScene.Read(new Scene("test"), Params("ambient.intensity = 1\n"), 1, null));
    }

    /// <summary>
    /// A 4000/s emitter with 4 s lifetime after 12 hours: over 10 s and across a clock wrap, every sampled slot's
    /// generation and age from the wrapped clock (ParticleClock, the shader's arithmetic) match exact double math. The
    /// old schedule (f32 run time x rate on the GPU) misses there, so the test covers the regime it fixes.
    /// </summary>
    [Fact]
    public void SpawnClockStaysExactAfterTwelveHours()
    {
        const float rate = 4000f;
        const uint capacity = 16000;
        const ulong start = 12UL * 3600 * ParticleClock.StepsPerSecond;
        var period = ParticleClock.Period(capacity);
        var nextWrap = (ulong)Math.Ceiling((Math.Floor(start * (double)rate / ParticleClock.StepsPerSecond / period) + 1) * period * ParticleClock.StepsPerSecond / rate);
        var naiveMisses = 0;
        var startWraps = ParticleClock.At(start, rate, capacity).Wraps;
        var wrapsSeen = new HashSet<uint>();
        foreach (var first in (ReadOnlySpan<ulong>)[start, nextWrap - 300])
        {
            for (var frame = first; frame < first + 600; frame += 7)
            {
                var clock = ParticleClock.At(frame, rate, capacity);
                wrapsSeen.Add(clock.Wraps);
                var naiveTime = (uint)frame * ParticlePass.StepSeconds;
                for (uint local = 0; local < capacity; local += 13)
                {
                    var exact = frame * (double)rate / ParticleClock.StepsPerSecond - local;
                    var generation = (uint)Math.Floor(exact / capacity);
                    var age = (exact - generation * (double)capacity) / rate;
                    var slot = ParticleClock.Slot(clock, local, rate, capacity)!.Value;
                    Assert.Equal(generation, slot.Generation);
                    Assert.InRange(slot.Age - age, -1e-4, 1e-4);
                    var naiveGeneration = (uint)MathF.Floor((naiveTime * rate - local) / capacity);
                    var naiveAge = naiveTime - (naiveGeneration * (float)capacity + local) / rate;
                    if (naiveGeneration != generation || Math.Abs(naiveAge - age) > 1e-4)
                        naiveMisses++;
                }
            }
        }
        Assert.True(startWraps > 0 && wrapsSeen.Contains(startWraps + 1), "the second window must cross a clock wrap");
        Assert.True(naiveMisses > 0, "the f32 run-time schedule should already be off after 12 hours");
    }

    [Fact]
    public void SpawnClockBeforeTheFirstWrapIsTheRunTime()
    {
        var clock = ParticleClock.At(90, 300f, 600);
        Assert.Equal(new SpawnClock(450f, 0), clock);
        Assert.Null(ParticleClock.Slot(clock, 451, 300f, 600));
        Assert.Equal((0u, 1f), ParticleClock.Slot(clock, 150, 300f, 600));
        Assert.Equal(2u, ParticleClock.Generations(1u << 20));
    }

    [Theory]
    [InlineData(0.1f, 1f, 0.1f)]
    [InlineData(0.1f, 0f, 0.1f)]
    [InlineData(0.1f, 2f, 1f)]
    [InlineData(0.1f, 1.5f, 0.55f)]
    public void ReactiveAlphaRaisesTheCurrentFrameWeight(float alpha, float currentAlpha, float expected) => Assert.Equal(expected, TaaMath.ReactiveAlpha(alpha, currentAlpha), 5);

    private static ParamFile Params(string text)
    {
        Assert.True(ParamFile.TryParse(text.Replace("\r\n", "\n"), out var file, out var error), error);
        return file;
    }

    private static void CompareSnapshot(string fileName, string actual)
    {
        var path = Path.Combine(SnapshotDirectory, fileName);
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            Directory.CreateDirectory(SnapshotDirectory);
            File.WriteAllText(path, actual);
            return;
        }
        Assert.True(File.Exists(path), $"snapshot {path} missing (run the tests once with {UpdateVariable}=1)");
        Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n"), actual);
    }
}

/// <summary>D23 particles on the GPU: a sprite cloud in front of the fog plane wall.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class ParticleGpuTests
{
    private const string CloudType = """
        spawn = lifetime size velocity brightness
        spawn.lifetime.min = 1
        spawn.lifetime.max = 2
        spawn.size.min = 0.04
        spawn.size.max = 0.08
        spawn.velocity.base = 0 0 0
        spawn.velocity.jitter = 0.2 0.2 0.2
        spawn.brightness.min = 0.5
        spawn.brightness.max = 1.5
        update = drag turbulence
        update.drag.rate = 1
        update.turbulence.strength = 0.2
        update.turbulence.scale = 1
        update.turbulence.speed = 0.5
        collide = colliders
        collide.colliders.response = die
        render = sprite light
        render.sprite.min_px = 1
        render.sprite.soft_depth = 0.1
        render.sprite.reactive = 0
        render.light.row = fog
        render.light.brightness = 1
        render.light.phase_g = 0
        render.light.ambient = 20

        """;

    private static HeadlessResult RenderCloud(ulong seed, bool particles, uint startFrame = 0) => Headless.Render(CloudScene(seed, particles, startFrame), 64, 64, new RenderSettings { BloomEnabled = false }, frames: 3);

    private static Scene CloudScene(ulong seed, bool particles, uint startFrame = 0)
    {
        var scene = BuiltinScenes.FogPlane();
        if (particles)
        {
            var type = ParticleType.Parse("cloud", CloudType.Replace("\r\n", "\n"), "cloud.particle", _ => null);
            var emitter = new ParticleEmitter("cloud", "cloud", EmitterShape.Box, new Vector3(0f, 0f, -5f), new Vector3(1.5f, 1.5f, 0.2f), 300f, 1f);
            scene.Particles = new ParticleScene { Types = new Dictionary<string, ParticleType> { ["cloud"] = type }, Emitters = [emitter], Seed = seed, StartFrame = startFrame };
        }
        return scene;
    }

    /// <summary>A window at 240 frames per second: three frames of four simulate nothing and draw the pools as they are (<see cref="RenderClock"/>).</summary>
    [Fact]
    public void FramesWithoutAStepStillDrawTheParticles()
    {
        var with = RenderAt240(true);
        var off = RenderAt240(false);
        var brighter = 0;
        for (var i = 0; i < with.Length; i += 4)
        {
            if (with[i] > off[i] + 2)
                brighter++;
        }
        Assert.True(brighter > 20, $"only {brighter} pixels brightened by particles");
    }

    private static byte[] RenderAt240(bool particles)
    {
        var scene = CloudScene(1, particles);
        var settings = new RenderSettings { BloomEnabled = false };
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, 64, 64);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        using var readback = new Readback(gpu, 64, 64);
        var camera = scene.DefaultCamera();
        renderer.FrameSeconds = 1.0 / 240.0;
        for (var frame = 0; frame < 240; frame++)
            renderer.Render(target, camera, settings, frame == 239 ? readback : null);
        Assert.Equal(0, gpu.ErrorCount);
        return [.. readback.Pixels];
    }

    /// <summary>Same seed: the same picture (D23 acceptance); another seed moves the particles; particles add light.</summary>
    [Fact]
    public void ParticlesAreDeterministicPerSeedAndVisible()
    {
        var first = RenderCloud(1, true);
        var again = RenderCloud(1, true);
        var other = RenderCloud(2, true);
        var off = RenderCloud(1, false);
        Assert.Equal(0, first.GpuErrors);
        Assert.Equal(600, first.ParticleSlots);
        AssertSame(first.Pixels, again.Pixels);
        Assert.True(Brightened(first, other) > 20, "another seed gave the same picture");
        var brighter = 0;
        for (var i = 0; i < first.Pixels.Length; i += 4)
        {
            if (first.Pixels[i] > off.Pixels[i] + 2)
                brighter++;
        }
        Assert.True(brighter > 20, $"only {brighter} pixels brightened by particles");
    }

    /// <summary>The clock started 12 hours in (spawn clock wrapped many times): the cloud is as full as at the start.</summary>
    [Fact]
    public void ParticlesStillSpawnAfterTwelveHours()
    {
        var off = RenderCloud(1, false);
        var early = RenderCloud(1, true);
        var late = RenderCloud(1, true, 12 * 3600 * ParticleClock.StepsPerSecond);
        Assert.Equal(0, late.GpuErrors);
        var earlyCount = Brightened(early, off);
        var lateCount = Brightened(late, off);
        Assert.InRange(lateCount, earlyCount / 2, earlyCount * 2);
    }

    /// <summary>
    /// Unlit particles flying into the wall: only what their hit list spawns there is seen, the same in every run, and
    /// nothing of it when they fly along the wall.
    /// </summary>
    [Fact]
    public void HitsSpawnTheListedTypesAtTheSurface()
    {
        var off = RenderHits(null, CloudType);
        var sprites = RenderHits("0 0 -4", CloudType);
        Assert.Equal(0, sprites.GpuErrors);
        // 300 flying ones, two sparks each.
        Assert.Equal(900, sprites.ParticleSlots);
        AssertSame(sprites.Pixels, RenderHits("0 0 -4", CloudType).Pixels);
        Assert.True(Brightened(sprites, off) > 20, $"only {Brightened(sprites, off)} pixels brightened by sparks");
        var rings = RenderHits("0 0 -4", RingType);
        Assert.Equal(0, rings.GpuErrors);
        Assert.True(Brightened(rings, off) > 20, $"only {Brightened(rings, off)} pixels brightened by rings");
        Assert.Equal(0, Brightened(RenderHits("1 0 0", CloudType), off));
    }

    /// <summary>
    /// How many sparks fly and how large they are follows <see cref="ParticlePass.SetHitScale"/>; spare slots and a scale of 1
    /// change no picture. The scene has no water, so its factors do nothing.
    /// </summary>
    [Fact]
    public void HitsScaleInCountAndSize()
    {
        var plain = RenderScaled(1, null, Vector2.One);
        AssertSame(plain, RenderScaled(2, null, Vector2.One));
        AssertSame(plain, RenderScaled(2, new Vector2(1f, 0f), new Vector2(1f, 3f)));
        var none = RenderScaled(2, Vector2.Zero, Vector2.One);
        var half = Light(RenderScaled(2, new Vector2(0.5f, 1f), Vector2.One), none);
        var one = Light(plain, none);
        var both = Light(RenderScaled(2, new Vector2(2f, 1f), Vector2.One), none);
        var large = Light(RenderScaled(2, Vector2.One, new Vector2(2f, 1f)), none);
        Assert.True(half > 0 && one > half * 1.3 && both > one * 1.3, $"light of 0.5, 1 and 2 times the sparks: {half}, {one}, {both}");
        Assert.True(large > one * 1.5, $"light of sparks twice as large: {large}, of the plain ones {one}");
    }

    private static byte[] RenderScaled(int blocks, Vector2? count, Vector2 size)
    {
        var scene = HitScene("0 0 -4", CloudType);
        var particles = scene.Particles!;
        scene.Particles = new ParticleScene { Types = particles.Types, Emitters = [particles.Emitters[0] with { HitBlocks = blocks }] };
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, 64, 64);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        using var readback = new Readback(gpu, 64, 64);
        if (count is { } factor)
            renderer.Graph.Passes.OfType<ParticlePass>().Single().SetHitScale("flying", factor, size);
        renderer.Render(target, scene.DefaultCamera(), new RenderSettings { BloomEnabled = false, TaaEnabled = false }, readback);
        Assert.Equal(0, gpu.ErrorCount);
        return [.. readback.Pixels];
    }

    private static long Light(byte[] picture, byte[] without) => picture.Zip(without, (a, b) => (long)a - b).Sum();

    private const string WaveType = "spawn = lifetime size\nspawn.lifetime.min = 0.5\nspawn.lifetime.max = 0.8\nspawn.size.min = 0.6\nspawn.size.max = 1\nrender = wave\nrender.wave.rings = 3\nrender.wave.strength = 0.7\nrender.wave.soft_depth = 0.1\nrender.wave.reactive = 0\n";

    /// <summary>The rings on water shade what is there: lighter on one side, darker on the other. A hit off the water has none.</summary>
    [Fact]
    public void WavesShadeOnlyTheWater()
    {
        var off = RenderPond(null);
        var on = RenderPond("water");
        Assert.Equal(0, on.GpuErrors);
        AssertSame(on.Pixels, RenderPond("water").Pixels);
        Assert.True(Brightened(on, off) > 20, $"only {Brightened(on, off)} pixels lighter");
        Assert.True(Brightened(off, on) > 20, $"only {Brightened(off, on)} pixels darker");
        Assert.Equal(off.Pixels, RenderPond("ground").Pixels);
    }

    /// <summary>Drops over the pond of the test scene, unlit, so that only the waves they send out are seen; null = none.</summary>
    private static HeadlessResult RenderPond(string? on)
    {
        var scene = TestScenes.Load("testbed/assets/pond/pond.scene");
        scene.Camera = new CameraPose(new Vector3(0f, 1.4f, 2.5f), 0f, -0.5f);
        var wave = ParticleType.Parse("wave", WaveType, "wave.particle", _ => null);
        var text = $"spawn = lifetime velocity\nspawn.lifetime.min = 1\nspawn.lifetime.max = 1\nspawn.velocity.base = 0 -4 0\nspawn.velocity.jitter = 0 0 0\ncollide = depth\ncollide.depth.thickness = 0.5\ncollide.depth.response = die\nhit = wave\nhit.wave.count = 1\nhit.wave.on = {on ?? "water"}\nrender = sprite light\nrender.sprite.min_px = 1\nrender.sprite.soft_depth = 0.1\nrender.sprite.reactive = 0\nrender.light.row = atmosphere\nrender.light.brightness = 0\nrender.light.phase_g = 0\nrender.light.ambient = 0\n";
        var type = ParticleType.Parse("falling", text, "falling.particle", _ => null, _ => wave);
        if (on != null)
            scene.Particles = new ParticleScene { Types = new Dictionary<string, ParticleType> { ["falling"] = type }, Emitters = [new ParticleEmitter("falling", "falling", EmitterShape.Box, new Vector3(0f, 1f, 0f), new Vector3(0.6f, 0.1f, 0.6f), 20f, 1f)] };
        return Headless.Render(scene, 256, 144, new RenderSettings { BloomEnabled = false }, frames: 3);
    }

    /// <summary>The planar reflection, drawn before the particles of the frame, shows those of the last one: here a cloud above the picture.</summary>
    [Fact]
    public void TheWaterReflectsParticles()
    {
        var off = RenderReflectedCloud(false);
        var on = RenderReflectedCloud(true);
        Assert.Equal(0, on.GpuErrors);
        Assert.True(Brightened(on, off) > 20, $"only {Brightened(on, off)} pixels lighter");
    }

    private static HeadlessResult RenderReflectedCloud(bool hasCloud)
    {
        var scene = TestScenes.Load("testbed/assets/pond/pond.scene");
        scene.Camera = new CameraPose(new Vector3(0f, 1.4f, 2.5f), 0f, -0.5f);
        var type = ParticleType.Parse("cloud", CloudType.Replace("row = fog", "row = atmosphere"), "cloud.particle", _ => null);
        if (hasCloud)
            scene.Particles = new ParticleScene { Types = new Dictionary<string, ParticleType> { ["cloud"] = type }, Emitters = [new ParticleEmitter("cloud", "cloud", EmitterShape.Box, new Vector3(0f, 2.6f, -1f), new Vector3(1.5f, 0.3f, 1f), 400f, 40f)] };
        var settings = new RenderSettings { BloomEnabled = false, TaaEnabled = false };
        settings.GpuDriven.Water.Reflection = true;
        settings.GpuDriven.Water.Reflectivity = 1f;
        return Headless.Render(scene, 256, 144, settings, frames: 3);
    }

    /// <summary>
    /// A type whose emitters are throttled to 0 is left out once its last particles are gone. Every picture on the way there
    /// and after it wakes up is the one of a renderer that never leaves it out.
    /// </summary>
    [Fact]
    public void SleepingTypesChangeNoPicture()
    {
        var (always, _) = RenderThrottled(true);
        var (saving, sleeping) = RenderThrottled(false);
        Assert.Equal(always.Count, saving.Count);
        for (var frame = 0; frame < always.Count; frame++)
            AssertSame(always[frame], saving[frame], $"frame {frame}: ");
        // Asleep from the start, awake, asleep after the last sparks, awake.
        Assert.Equal(2, sleeping[10]);
        Assert.Equal(0, sleeping[40]);
        Assert.Equal(0, sleeping[130]);
        Assert.Equal(2, sleeping[255]);
        Assert.Equal(0, sleeping[299]);
        Assert.False(always[299].AsSpan().SequenceEqual(always[255]), "nothing to see after waking up");
    }

    /// <summary>
    /// The emitters at the end of a pool sleep on their own, with what they hit: the first one flies on meanwhile, and no
    /// picture changes.
    /// </summary>
    [Fact]
    public void TheEndOfAPoolSleepsAlone()
    {
        var (always, all) = RenderHalfThrottled(true);
        var (saving, used) = RenderHalfThrottled(false);
        for (var frame = 0; frame < always.Count; frame++)
            AssertSame(always[frame], saving[frame], $"frame {frame}: ");
        Assert.All(all, slots => Assert.Equal(all[0], slots));
        Assert.Equal(all[0] / 2, used[10]);
        Assert.Equal(all[0], used[40]);
        Assert.Equal(all[0], used[130]);
        Assert.Equal(all[0] / 2, used[255]);
        Assert.Equal(all[0], used[299]);
    }

    private static (List<byte[]> Frames, List<int> UsedSlots) RenderHalfThrottled(bool keepAwake)
    {
        var scene = HitScene("0 0 -4", CloudType);
        var particles = scene.Particles!;
        scene.Particles = new ParticleScene { Types = particles.Types, Emitters = [particles.Emitters[0], particles.Emitters[0] with { Name = "late" }] };
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, 64, 64);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        using var readback = new Readback(gpu, 64, 64);
        var pass = renderer.Graph.Passes.OfType<ParticlePass>().Single();
        pass.KeepAwake = keepAwake;
        var frames = new List<byte[]>();
        var used = new List<int>();
        for (var frame = 0; frame < 300; frame++)
        {
            pass.SetThrottle("late", frame is >= 30 and < 60 or >= 270 ? 0.6f : 0f);
            renderer.Render(target, scene.DefaultCamera(), new RenderSettings { BloomEnabled = false, TaaEnabled = false }, readback);
            frames.Add([.. readback.Pixels]);
            used.Add(pass.UsedSlots);
        }
        Assert.Equal(0, gpu.ErrorCount);
        return (frames, used);
    }

    /// <summary>
    /// The same picture up to the order the particles were blended in, which may change from run to run: the tolerance of
    /// the picture check, 0.05 % of the pixels more than 2 levels off (but at least 2 pixels in these small ones).
    /// </summary>
    private static void AssertSame(byte[] expected, byte[] actual, string what = "")
    {
        Assert.Equal(expected.Length, actual.Length);
        var off = 0;
        for (var pixel = 0; pixel < expected.Length; pixel += 4)
        {
            if (Enumerable.Range(pixel, 3).Any(i => Math.Abs(expected[i] - actual[i]) > 2))
                off++;
        }
        Assert.True(off <= Math.Max(expected.Length / 4 * 0.0005, 2), $"{what}{off} pixels differ");
    }

    private static (List<byte[]> Frames, List<int> Sleeping) RenderThrottled(bool keepAwake)
    {
        var scene = HitScene("0 0 -4", CloudType);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, 64, 64);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null);
        using var readback = new Readback(gpu, 64, 64);
        var pass = renderer.Graph.Passes.OfType<ParticlePass>().Single();
        pass.KeepAwake = keepAwake;
        var frames = new List<byte[]>();
        var sleeping = new List<int>();
        for (var frame = 0; frame < 300; frame++)
        {
            pass.SetThrottle("flying", frame is >= 30 and < 60 or >= 270 ? 0.6f : 0f);
            renderer.Render(target, scene.DefaultCamera(), new RenderSettings { BloomEnabled = false, TaaEnabled = false }, readback);
            frames.Add([.. readback.Pixels]);
            sleeping.Add(pass.Sleeping);
        }
        Assert.Equal(0, gpu.ErrorCount);
        return (frames, sleeping);
    }

    private const string RingType = "spawn = lifetime size\nspawn.lifetime.min = 0.4\nspawn.lifetime.max = 0.6\nspawn.size.min = 0.5\nspawn.size.max = 0.8\nrender = ring light\nrender.ring.width = 0.2\nrender.ring.min_px = 1\nrender.ring.soft_depth = 0.1\nrender.ring.reactive = 0\nrender.light.row = fog\nrender.light.brightness = 1\nrender.light.phase_g = 0\nrender.light.ambient = 20\n";

    /// <param name="velocity">null = no particles.</param>
    private static HeadlessResult RenderHits(string? velocity, string sparkType) => Headless.Render(HitScene(velocity, sparkType), 64, 64, new RenderSettings { BloomEnabled = false }, frames: 3);

    private static Scene HitScene(string? velocity, string sparkType)
    {
        // The wall is 50 m away: look at it from 5 m.
        var scene = BuiltinScenes.FogPlane();
        scene.Camera = new CameraPose(new Vector3(0f, 0f, -45f), 0f, 0f);
        var spark = ParticleType.Parse("spark", sparkType.Replace("\r\n", "\n"), "spark.particle", _ => null);
        var text = $"spawn = lifetime velocity\nspawn.lifetime.min = 1\nspawn.lifetime.max = 1\nspawn.velocity.base = {velocity ?? "0 0 0"}\nspawn.velocity.jitter = 0 0 0\ncollide = depth\ncollide.depth.thickness = 0.5\ncollide.depth.response = die\nhit = spark\nhit.spark.count = 2\nrender = sprite light\nrender.sprite.min_px = 1\nrender.sprite.soft_depth = 0.1\nrender.sprite.reactive = 0\nrender.light.row = fog\nrender.light.brightness = 0\nrender.light.phase_g = 0\nrender.light.ambient = 0\n";
        var type = ParticleType.Parse("flying", text, "flying.particle", _ => null, _ => spark);
        var emitter = new ParticleEmitter("flying", "flying", EmitterShape.Box, new Vector3(0f, 0f, -49f), new Vector3(1.5f, 1.5f, 0.2f), 300f, 1f);
        if (velocity != null)
            scene.Particles = new ParticleScene { Types = new Dictionary<string, ParticleType> { ["flying"] = type }, Emitters = [emitter] };
        return scene;
    }

    private static int Brightened(HeadlessResult result, HeadlessResult off)
    {
        var count = 0;
        for (var i = 0; i < result.Pixels.Length; i += 4)
        {
            if (result.Pixels[i] > off.Pixels[i] + 2)
                count++;
        }
        return count;
    }
}
