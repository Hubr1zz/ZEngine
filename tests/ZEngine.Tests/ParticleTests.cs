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
                File.Copy(Path.Combine(TypesDirectory, "drip" + ParticleType.Extension), Path.Combine(root, folder, "drip" + ParticleType.Extension));
            }
            var source = new Scene("test") { Source = TestScenes.Compose("entity.a.emitter.type = one/drip.particle\nentity.b.emitter.type = two/drip.particle\n"), AssetRoot = root };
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

    /// <summary>Same seed: identical pixels (D23 acceptance); another seed moves the particles; particles add light.</summary>
    [Fact]
    public void ParticlesAreDeterministicPerSeedAndVisible()
    {
        var first = RenderCloud(1, true);
        var again = RenderCloud(1, true);
        var other = RenderCloud(2, true);
        var off = RenderCloud(1, false);
        Assert.Equal(0, first.GpuErrors);
        Assert.Equal(600, first.ParticleSlots);
        Assert.Equal(first.Pixels, again.Pixels);
        Assert.NotEqual(first.Pixels, other.Pixels);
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
