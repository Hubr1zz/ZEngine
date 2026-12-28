using System.Diagnostics;
using System.Globalization;
using System.Text;
using ZEngine.Animation;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Simulation;

namespace ZTestbed;

/// <summary>
/// --scene lizard|creatures --headless: runs the game's creature scene one simulation tick per frame (neutral input),
/// renders each frame offscreen with the third-person camera on creature 0, started behind it (or the fixed --cam) and writes frame_####.png every
/// --save-every frames, a contact sheet of those frames, the last frame as frame.png, and metrics.txt: creature 0's S3
/// metrics, the budget scheduler's schedule and measured costs (wall time is measured here only, the scheduler never
/// sees it), and per-plan rig costs at full and reduced detail for the cost_*_us estimates in the creature files. With
/// --bench it also times the GPU passes and reports the lighting (incl. the D22 capsule loop) and small AO pass costs.
/// </summary>
internal static class CreatureBurst
{
    public const int DefaultFrames = 600;
    public const int DefaultSaveEvery = 30;
    private const int SheetColumns = 4;
    private const int ThumbnailDivisor = 4;
    private const int CalibrationTicks = 300;

    /// <param name="scene">What is drawn, the creatures' boxes in it: the view's own scene, or the one of <paramref name="stream"/>.</param>
    /// <param name="stream">The scene as a world of one region, or null when it is loaded whole.</param>
    public static int Run(Options options, CreatureView view, Scene scene, StreamSession? stream, RenderSettings settings, string bakeDirectory)
    {
        var frames = options.Frames > 0 ? options.Frames : DefaultFrames;
        var saveEvery = options.SaveEvery > 0 ? options.SaveEvery : DefaultSaveEvery;
        var outDir = Path.GetFullPath(options.Out!);
        Directory.CreateDirectory(outDir);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, options.Width, options.Height);
        using var renderer = new Renderer(gpu, scene, target.Format, null, bakeDirectory);
        using var readback = new Readback(gpu, options.Width, options.Height);
        renderer.PrepareProbes(settings);
        var timing = options.Bench && renderer.EnableGpuTiming();
        double lightingMs = 0;
        double ssaoMs = 0;
        var timedFrames = 0;
        long capsules = 0;
        using var world = view.CreateWorld(options.Seed, FixedTimestep.DefaultTickRate);
        if (stream != null)
        {
            stream.Attach(world, view.Game);
            view.Connect(world);
        }
        var animator = view.Animator!;
        var metrics = new CreatureMetrics(animator.Rigs[0]);
        var thumbnails = new List<byte[]>();
        var input = InputFrame.Neutral(view.Game.Input);
        var field = world.Get<CreatureField>()!;
        var orbit = new OrbitCamera();
        orbit.Reset(OrbitCamera.YawAlong(field.Creatures[0].Frame.Forward));
        long simTicks = 0;
        long animTicks = 0;
        double estimated = 0;
        long evaluations = 0;
        var maxEvaluations = 0;
        for (var frame = 0; frame < frames; frame++)
        {
            var start = Stopwatch.GetTimestamp();
            world.Step(input);
            var simulated = Stopwatch.GetTimestamp();
            view.AfterTick(world);
            simTicks += simulated - start;
            animTicks += Stopwatch.GetTimestamp() - simulated;
            estimated += animator.EstimatedMicroseconds;
            evaluations += animator.Evaluations;
            maxEvaluations = Math.Max(maxEvaluations, animator.Evaluations);
            metrics.Sample(field.Creatures[0], field.Terrain);
            view.Apply(renderer, world, 1f);
            var camera = options.Camera ?? orbit.Follow(field.PositionOf(0), world.TickSeconds, field.Surface);
            var last = frame == frames - 1;
            var save = frame % saveEvery == 0 || last;
            var stats = renderer.Render(target, camera, settings, save ? readback : null);
            if (timing && stats.Gpu is { } gpuTimes && frame > 0)
            {
                lightingMs += gpuTimes.LightingMs;
                ssaoMs += gpuTimes.SsaoMs;
                capsules += renderer.OccluderCount;
                timedFrames++;
            }
            if (!save)
                continue;
            if (frame % saveEvery == 0)
            {
                PngWriter.Write(Path.Combine(outDir, $"frame_{frame:D4}.png"), readback.Width, readback.Height, readback.Pixels);
                if (readback.Width >= ThumbnailDivisor && readback.Height >= ThumbnailDivisor)
                    thumbnails.Add(Downscale(readback.Pixels, readback.Width, readback.Height, ThumbnailDivisor));
            }
            if (last)
                PngWriter.Write(Path.Combine(outDir, "frame.png"), readback.Width, readback.Height, readback.Pixels);
        }
        var sheetPath = Path.Combine(outDir, "sheet.png");
        WriteSheet(sheetPath, thumbnails, options.Width / ThumbnailDivisor, options.Height / ThumbnailDivisor);
        var lods = animator.Lods.ToArray();
        var builder = new StringBuilder();
        builder.Append(CultureInfo.InvariantCulture, $"creatures: {frames} tick(s), seed {options.Seed}, {view.Game.Describe(world)}, end hash 0x{world.ComputeHash():X16}\n");
        builder.Append(metrics.Summary());
        builder.Append(CultureInfo.InvariantCulture, $"cost: sim {Micro(simTicks) / frames:F1} us/tick, anim {Micro(animTicks) / frames:F1} us/tick measured ({field.Parallelism} shard(s)), anim {estimated / frames:F1} us/tick estimated by the scheduler (budget {view.Budget.BudgetMicroseconds:F0} us)\n");
        builder.Append(CultureInfo.InvariantCulture, $"schedule: {(double)evaluations / frames:F2} rig evaluations/tick (max {maxEvaluations}); last tick full {lods.Count(lod => lod.Tier == RigTier.Full)}, reduced {lods.Count(lod => lod.Tier == RigTier.Reduced)}, hidden {lods.Count(lod => lod.Tier == RigTier.Hidden)}; intervals 1/2/4/8: {string.Join("/", AnimationBudget.Intervals.ToArray().Select(interval => lods.Count(lod => lod.Tier != RigTier.Hidden && lod.Interval == interval)))}\n");
        if (timedFrames > 0)
            builder.Append(CultureInfo.InvariantCulture, $"gpu: lighting avg {lightingMs / timedFrames:F3} ms with {(double)capsules / timedFrames:F1} occluder capsule(s) (ao.capsule.enabled {(settings.AoCapsuleEnabled ? 1 : 0)}), ssao avg {ssaoMs / timedFrames:F3} ms, {options.Width}x{options.Height}\n");
        builder.Append(Calibrate(view, stream, options.Seed));
        var summary = builder.ToString();
        File.WriteAllText(Path.Combine(outDir, "metrics.txt"), summary);
        Console.Write(summary);
        Console.WriteLine($"creatures: {thumbnails.Count} frame(s) every {saveEvery} + contact sheet -> {sheetPath}");
        if (gpu.ErrorCount > 0)
        {
            Console.Error.WriteLine($"error: {gpu.ErrorCount} wgpu error(s) reported");
            return ExitCodes.RuntimeError;
        }
        return ExitCodes.Success;
    }

    private static double Micro(long ticks) => ticks * 1e6 / Stopwatch.Frequency;

    // Average wall time of one rig evaluation per plan at full and at reduced detail (interval 1, one thread), over a
    // fresh run of the same field: the numbers to put in creature.anim.cost_full_us / cost_reduced_us.
    private static string Calibrate(CreatureView view, StreamSession? stream, ulong seed)
    {
        var builder = new StringBuilder();
        foreach (var tier in (ReadOnlySpan<RigTier>)[RigTier.Full, RigTier.Reduced])
        {
            using var world = view.NewWorld(seed, FixedTimestep.DefaultTickRate);
            stream?.Attach(world, view.Game);
            var field = world.Get<CreatureField>()!;
            if (stream != null)
                field.Connect(world);
            var rigs = field.Creatures.Select(creature => new CreatureRig(view.RigParams[creature.PlanIndex], creature.Plan, seed)).ToArray();
            var ticks = new long[field.Plans.Count];
            var counts = new long[field.Plans.Count];
            var input = InputFrame.Neutral(view.Game.Input);
            var lod = new RigLod(tier, 1);
            for (var tick = 0; tick < CalibrationTicks; tick++)
            {
                world.Step(input);
                for (var i = 0; i < rigs.Length; i++)
                {
                    var start = Stopwatch.GetTimestamp();
                    rigs[i].Tick(field.Creatures[i], field.Collision, world.Tick, world.TickSeconds, lod);
                    if (tick < 30)
                        continue;
                    ticks[field.Creatures[i].PlanIndex] += Stopwatch.GetTimestamp() - start;
                    counts[field.Creatures[i].PlanIndex]++;
                }
            }
            for (var plan = 0; plan < field.Plans.Count; plan++)
            {
                if (counts[plan] > 0)
                    builder.Append(CultureInfo.InvariantCulture, $"rig cost {field.Plans[plan].Name} {tier.ToString().ToLowerInvariant()}: {Micro(ticks[plan]) / counts[plan]:F1} us per evaluation\n");
            }
        }
        return builder.ToString();
    }

    // Box filter by an integer factor (RGBA8).
    private static byte[] Downscale(byte[] pixels, int width, int height, int factor)
    {
        var outWidth = width / factor;
        var outHeight = height / factor;
        var result = new byte[outWidth * outHeight * 4];
        for (var y = 0; y < outHeight; y++)
        {
            for (var x = 0; x < outWidth; x++)
            {
                for (var channel = 0; channel < 4; channel++)
                {
                    var sum = 0;
                    for (var dy = 0; dy < factor; dy++)
                    {
                        for (var dx = 0; dx < factor; dx++)
                            sum += pixels[((y * factor + dy) * width + x * factor + dx) * 4 + channel];
                    }
                    result[(y * outWidth + x) * 4 + channel] = (byte)(sum / (factor * factor));
                }
            }
        }
        return result;
    }

    private static void WriteSheet(string path, List<byte[]> thumbnails, int width, int height)
    {
        if (thumbnails.Count == 0 || width == 0 || height == 0)
            return;
        var columns = Math.Min(SheetColumns, thumbnails.Count);
        var rows = (thumbnails.Count + columns - 1) / columns;
        var sheetWidth = columns * width;
        var sheet = new byte[sheetWidth * rows * height * 4];
        for (var i = 0; i < thumbnails.Count; i++)
        {
            var left = i % columns * width;
            var top = i / columns * height;
            for (var y = 0; y < height; y++)
                Array.Copy(thumbnails[i], y * width * 4, sheet, ((top + y) * sheetWidth + left) * 4, width * 4);
        }
        PngWriter.Write(path, sheetWidth, rows * height, sheet);
    }
}
