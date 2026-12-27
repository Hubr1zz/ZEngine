using System.Text.Json;
using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Simulation;

namespace ZTestbed;

/// <summary>--headless: offscreen frames, frame.png and run.json in --out.</summary>
internal static class HeadlessRun
{
    public const int BenchFrames = 300;

    public static int Run(Options options, Scene scene, CameraPose camera, RenderSettings settings, double loadMs, DateTime processStart, string bakeDirectory, IGame game, string? root)
    {
        var frames = 1;
        if (options.Bench)
            frames = BenchFrames;
        else if (options.Frames > 0)
            frames = options.Frames;
        var outDir = Path.GetFullPath(options.Out!);
        Directory.CreateDirectory(outDir);

        Action<int, byte[]>? sink = null;
        if (options.SaveEvery > 0)
            sink = (index, pixels) => SaveFrame(outDir, options, index, pixels);
        var result = Headless.Render(scene, options.Width, options.Height, settings, camera, frames, options.Bench, bakeDirectory, null, options.CameraTo, sink, options.Ui == null ? null : (gpu, format) => new HeadlessUi(gpu, format, options, game, root));
        var pngPath = Path.Combine(outDir, "frame.png");
        PngWriter.Write(pngPath, result.Width, result.Height, result.Pixels);
        var startupToPngMs = (DateTime.UtcNow - processStart).TotalMilliseconds;

        WriteRunJson(Path.Combine(outDir, "run.json"), options, scene, result, loadMs, startupToPngMs);
        var frameStats = Stats.Of(result.FrameMs, options.Bench);
        Console.WriteLine($"headless: {scene.Name} {result.Width}x{result.Height} on {result.AdapterName} ({result.Backend}), {frames} frame(s), avg {frameStats.Average:F3} ms, p95 {frameStats.P95:F3} ms, {result.ShadowLayers} shadow layer(s), {result.MeshDraws} mesh draw(s) ({result.MeshDrawsCulled} culled) -> {pngPath}");
        if (result.TaaWarmupFrames > 0)
            Console.WriteLine($"taa: {result.TaaWarmupFrames} warm-up frame(s) at the first pose before the saved frame(s) (taa.converge_frames {settings.TaaConvergeFrames})");
        if (result.ShadowGpuMs != null && result.MainGpuMs != null)
        {
            var shadowStats = Stats.Of(result.ShadowGpuMs, options.Bench);
            var mainStats = Stats.Of(result.MainGpuMs, options.Bench);
            var lightingStats = Stats.Of(result.LightingGpuMs!, options.Bench);
            Console.WriteLine($"gpu: shadow passes avg {shadowStats.Average:F3} ms p95 {shadowStats.P95:F3} ms, geometry..present avg {mainStats.Average:F3} ms p95 {mainStats.P95:F3} ms, lighting avg {lightingStats.Average:F3} ms p95 {lightingStats.P95:F3} ms");
            var steady = SteadyFrames(result.FroxelConverged!);
            var froxelStats = Stats.Of(Pick(result.FroxelGpuMs!, steady), options.Bench && steady.Length == frames);
            var fogApplyStats = Stats.Of(result.FogApplyGpuMs!, options.Bench);
            var bloomStats = Stats.Of(result.BloomGpuMs!, options.Bench);
            var atmosphere = Stats.Of(Pick(Sum(result.FroxelGpuMs!, result.FogApplyGpuMs!, result.BloomGpuMs!), steady), options.Bench && steady.Length == frames);
            Console.WriteLine($"gpu: froxel avg {froxelStats.Average:F3} ms p95 {froxelStats.P95:F3} ms, fog_apply avg {fogApplyStats.Average:F3} ms p95 {fogApplyStats.P95:F3} ms, bloom avg {bloomStats.Average:F3} ms p95 {bloomStats.P95:F3} ms, froxel+fog_apply+bloom avg {atmosphere.Average:F3} ms p95 {atmosphere.P95:F3} ms ({frames - steady.Length} converge frame(s) excluded)");
            var taaStats = Stats.Of(result.TaaGpuMs!, options.Bench);
            Console.WriteLine($"gpu: taa avg {taaStats.Average:F3} ms p95 {taaStats.P95:F3} ms ({TaaState(result)})");
            if (result.SpanGpuMs != null)
                Console.WriteLine($"gpu (S5 spans): {string.Join(", ", result.SpanNames!.Select((name, k) => $"{name} avg {Stats.Of(result.SpanGpuMs[k], options.Bench).Average:F3} ms p95 {Stats.Of(result.SpanGpuMs[k], options.Bench).P95:F3} ms max {Stats.Of(result.SpanGpuMs[k], options.Bench).Max:F3} ms"))}");
            for (var k = 0; k < result.PassGpuMs?.Length; k++)
            {
                var passStats = Stats.Of(result.PassGpuMs[k], options.Bench);
                if (passStats.Max > 0)
                    Console.WriteLine($"gpu: {result.PassNames![k]} avg {passStats.Average:F3} ms p95 {passStats.P95:F3} ms max {passStats.Max:F3} ms");
            }
            if (result.DrawCounts != null)
                Console.WriteLine($"gpu-driven: {result.ResidentInstances} resident instance(s), {result.GrassSlotInstances} grass slot(s); drawn last frame: {string.Join(", ", result.DrawNames.Select((name, d) => $"{name} {result.DrawCounts[d]}"))}");
            var ssaoStats = Stats.Of(result.SsaoGpuMs!, options.Bench);
            Console.WriteLine($"gpu: ssao avg {ssaoStats.Average:F3} ms p95 {ssaoStats.P95:F3} ms (ao.samples {settings.AoSamples}, ao.radius {settings.AoRadius})");
            var contactStats = Stats.Of(result.ContactGpuMs!, options.Bench);
            Console.WriteLine($"gpu: contact_shadow avg {contactStats.Average:F3} ms p95 {contactStats.P95:F3} ms (shadow.contact.enabled {(settings.ContactShadowEnabled ? 1 : 0)}, steps {settings.ContactShadowSteps}, length {settings.ContactShadowLength})");
            var presentStats = Stats.Of(result.PresentGpuMs!, options.Bench);
            var decalStats = Stats.Of(result.DecalGpuMs!, options.Bench);
            Console.WriteLine($"gpu: present avg {presentStats.Average:F3} ms p95 {presentStats.P95:F3} ms, decal avg {decalStats.Average:F3} ms p95 {decalStats.P95:F3} ms ({scene.Decals.Count} decals)");
            var clusterStats = Stats.Of(result.ClusterCpuMs, options.Bench);
            Console.WriteLine($"cpu: cluster grid avg {clusterStats.Average:F3} ms p95 {clusterStats.P95:F3} ms ({result.ClusterItems} entries in {ClusterGrid.CellCount} cells)");
            if (result.ParticleSlots > 0)
            {
                var particleStats = Stats.Of(result.ParticleGpuMs!, options.Bench);
                Console.WriteLine($"gpu: particles avg {particleStats.Average:F3} ms p95 {particleStats.P95:F3} ms ({result.ParticleSlots} slots, simulation + draw)");
            }
            if (options.Ui != null)
            {
                var uiStats = Stats.Of(result.UiGpuMs!, options.Bench);
                Console.WriteLine($"gpu: ui avg {uiStats.Average:F3} ms p95 {uiStats.P95:F3} ms");
            }
            var convergeMs = ConvergeMs(result.FroxelGpuMs!, result.FroxelConverged!);
            if (convergeMs >= 0)
                Console.WriteLine($"gpu: froxel converge frame {convergeMs:F3} ms ({settings.FroxelConvergeFrames} inject dispatches)");
        }
        if (result.GpuErrors > 0)
        {
            Console.Error.WriteLine($"error: {result.GpuErrors} wgpu error(s) reported");
            return ExitCodes.RuntimeError;
        }
        return ExitCodes.Success;
    }

    private static void WriteRunJson(string path, Options options, Scene scene, HeadlessResult result, double loadMs, double startupToPngMs)
    {
        using var stream = File.Create(path);
        using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WriteString("scene", options.Scene);
        json.WriteString("scene_name", scene.Name);
        json.WriteNumber("width", result.Width);
        json.WriteNumber("height", result.Height);
        json.WriteString("adapter", result.AdapterName);
        json.WriteString("backend", result.Backend);
        json.WriteString("runtime", RuntimeKind());
        json.WriteNumber("frames", result.FrameMs.Length);
        json.WriteNumber("load_ms", Math.Round(loadMs, 3));
        json.WriteNumber("device_ms", Math.Round(result.DeviceMs, 3));
        json.WriteNumber("setup_ms", Math.Round(result.SetupMs, 3));
        json.WriteNumber("startup_to_png_ms", Math.Round(startupToPngMs, 3));
        json.WriteNumber("gpu_errors", result.GpuErrors);
        json.WriteNumber("shadow_layers", result.ShadowLayers);
        json.WriteNumber("mesh_draws", result.MeshDraws);
        json.WriteNumber("mesh_draws_culled", result.MeshDrawsCulled);
        json.WriteNumber("mesh_late_draws", result.MeshLateDraws);
        json.WriteStartArray("mesh_levels");
        foreach (var level in result.MeshLevels)
        {
            json.WriteStartObject();
            json.WriteNumber("draws", level.Draws);
            json.WriteNumber("triangles", level.Triangles);
            json.WriteNumber("shadow_draws", level.ShadowDraws);
            json.WriteNumber("shadow_triangles", level.ShadowTriangles);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteNumber("mesh_shadow_views_unculled", result.MeshUnculledShadowViews);
        json.WriteNumber("particle_slots", result.ParticleSlots);
        json.WriteString("taa", TaaState(result));
        json.WriteNumber("taa_warmup_frames", result.TaaWarmupFrames);
        WriteStats(json, "frame_ms", Stats.Of(result.FrameMs, options.Bench));
        WriteStats(json, "cluster_cpu_ms", Stats.Of(result.ClusterCpuMs, options.Bench));
        json.WriteNumber("cluster_items", result.ClusterItems);
        WriteStats(json, "submit_to_readback_ms", Stats.Of(result.SubmitToReadbackMs, options.Bench));
        if (result.ShadowGpuMs != null && result.MainGpuMs != null)
        {
            WriteStats(json, "gpu_shadow_ms", Stats.Of(result.ShadowGpuMs, options.Bench));
            WriteStats(json, "gpu_geometry_to_present_ms", Stats.Of(result.MainGpuMs, options.Bench));
            WriteStats(json, "gpu_lighting_ms", Stats.Of(result.LightingGpuMs!, options.Bench));
            var steady = SteadyFrames(result.FroxelConverged!);
            var skipFirst = options.Bench && steady.Length == result.FrameMs.Length;
            WriteStats(json, "gpu_froxel_ms", Stats.Of(Pick(result.FroxelGpuMs!, steady), skipFirst));
            WriteStats(json, "gpu_fog_apply_ms", Stats.Of(result.FogApplyGpuMs!, options.Bench));
            WriteStats(json, "gpu_bloom_ms", Stats.Of(result.BloomGpuMs!, options.Bench));
            WriteStats(json, "gpu_taa_ms", Stats.Of(result.TaaGpuMs!, options.Bench));
            WriteStats(json, "gpu_ssao_ms", Stats.Of(result.SsaoGpuMs!, options.Bench));
            WriteStats(json, "gpu_contact_shadow_ms", Stats.Of(result.ContactGpuMs!, options.Bench));
            WriteStats(json, "gpu_particle_ms", Stats.Of(result.ParticleGpuMs!, options.Bench));
            WriteStats(json, "gpu_particle_sim_ms", Stats.Of(result.ParticleSimGpuMs!, options.Bench));
            WriteStats(json, "gpu_particle_draw_ms", Stats.Of(result.ParticleDrawGpuMs!, options.Bench));
            WriteStats(json, "gpu_ui_ms", Stats.Of(result.UiGpuMs!, options.Bench));
            WriteStats(json, "gpu_present_ms", Stats.Of(result.PresentGpuMs!, options.Bench));
            WriteStats(json, "gpu_decal_ms", Stats.Of(result.DecalGpuMs!, options.Bench));
            WriteStats(json, "gpu_froxel_fog_apply_bloom_ms", Stats.Of(Pick(Sum(result.FroxelGpuMs!, result.FogApplyGpuMs!, result.BloomGpuMs!), steady), skipFirst));
            json.WriteNumber("froxel_converge_frames", result.FrameMs.Length - steady.Length);
            json.WriteNumber("gpu_froxel_converge_ms", Math.Round(ConvergeMs(result.FroxelGpuMs!, result.FroxelConverged!), 4));
            for (var k = 0; k < result.PassGpuMs?.Length; k++)
                WriteStats(json, $"gpu_pass_{result.PassNames![k]}_ms", Stats.Of(result.PassGpuMs[k], options.Bench));
            for (var k = 0; k < result.ReflectionGpuMs.Length; k++)
                WriteStats(json, $"gpu_reflection_{result.ReflectionNames![k]}_ms", Stats.Of(result.ReflectionGpuMs[k], options.Bench));
            if (result.ReflectionGpuMs.Length > 0)
            {
                WriteStats(json, "gpu_reflection_ms", Stats.Of(Sum(result.ReflectionGpuMs), options.Bench));
                json.WriteStartArray("reflection_mesh_levels");
                foreach (var level in result.ReflectionLevels)
                {
                    json.WriteStartObject();
                    json.WriteNumber("draws", level.Draws);
                    json.WriteNumber("triangles", level.Triangles);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            for (var k = 0; k < result.SpanGpuMs?.Length; k++)
                WriteStats(json, $"gpu_s5_{result.SpanNames![k]}_ms", Stats.Of(result.SpanGpuMs[k], options.Bench));
            if (result.DrawCounts != null)
            {
                json.WriteNumber("gpu_driven_resident_instances", result.ResidentInstances);
                json.WriteNumber("gpu_driven_grass_slot_instances", result.GrassSlotInstances);
                json.WriteStartObject("gpu_driven_drawn_last_frame");
                for (var d = 0; d < result.DrawCounts.Length; d++)
                    json.WriteNumber(result.DrawNames[d], result.DrawCounts[d]);
                json.WriteEndObject();
            }
        }
        else
        {
            json.WriteString("gpu_timing", options.Bench ? "timestamp queries not supported by the device" : "off (enabled with --bench)");
        }
        json.WriteStartArray("submit_to_readback_ms_per_frame");
        foreach (var value in result.SubmitToReadbackMs)
            json.WriteNumberValue(Math.Round(value, 4));
        json.WriteEndArray();
        json.WriteEndObject();
    }

    /// <summary>
    /// "aot" under Native AOT (no JIT compiled any method). RuntimeFeature.IsDynamicCodeSupported is not usable:
    /// PublishAot=true also sets it to false for JIT builds.
    /// </summary>
    private static string RuntimeKind()
    {
        if (System.Runtime.JitInfo.GetCompiledMethodCount() > 0)
            return "jit";
        return "aot";
    }

    /// <summary>"on" = resolve + sharpen ran, "off" = the taa pass was the pass-through copy (its time is that copy).</summary>
    private static string TaaState(HeadlessResult result)
    {
        if (result.TaaActive)
            return "on";
        return "off (pass-through copy)";
    }

    private static void SaveFrame(string outDir, Options options, int index, byte[] pixels)
    {
        if ((index + 1) % options.SaveEvery != 0)
            return;
        PngWriter.Write(Path.Combine(outDir, $"frame_{index + 1:D4}.png"), options.Width, options.Height, pixels);
    }

    /// <summary>Indices of frames whose froxel pass did not converge (all frames when none is steady).</summary>
    private static int[] SteadyFrames(bool[] converged)
    {
        var steady = Enumerable.Range(0, converged.Length).Where(i => !converged[i]).ToArray();
        if (steady.Length == 0)
            return Enumerable.Range(0, converged.Length).ToArray();
        return steady;
    }

    private static double[] Pick(double[] values, int[] indices) => indices.Select(i => values[i]).ToArray();

    /// <summary>GPU froxel time of the first converge frame, or -1.</summary>
    private static double ConvergeMs(double[] froxel, bool[] converged)
    {
        var index = Array.IndexOf(converged, true);
        if (index < 0)
            return -1;
        return froxel[index];
    }

    private static double[] Sum(params double[][] parts)
    {
        var sum = new double[parts[0].Length];
        foreach (var part in parts)
        {
            for (var i = 0; i < sum.Length; i++)
                sum[i] += part[i];
        }
        return sum;
    }

    private static void WriteStats(Utf8JsonWriter json, string name, Stats stats)
    {
        json.WriteStartObject(name);
        json.WriteNumber("avg", Math.Round(stats.Average, 4));
        json.WriteNumber("p95", Math.Round(stats.P95, 4));
        json.WriteNumber("min", Math.Round(stats.Min, 4));
        json.WriteNumber("max", Math.Round(stats.Max, 4));
        json.WriteNumber("first", Math.Round(stats.First, 4));
        json.WriteNumber("samples", stats.Samples);
        json.WriteEndObject();
    }
}

/// <summary>Frame time summary. In bench mode the first (warm-up) frame is excluded from avg/p95/min/max.</summary>
internal readonly record struct Stats(double Average, double P95, double Min, double Max, double First, int Samples)
{
    public static Stats Of(double[] values, bool skipFirst)
    {
        var samples = values;
        if (skipFirst && values.Length > 1)
            samples = values[1..];
        var sorted = samples.OrderBy(v => v).ToArray();
        var p95Index = (int)Math.Ceiling(sorted.Length * 0.95) - 1;
        return new Stats(sorted.Average(), sorted[Math.Clamp(p95Index, 0, sorted.Length - 1)], sorted[0], sorted[^1], values[0], sorted.Length);
    }
}
