using System.Numerics;
using System.Runtime.InteropServices;
using Xunit.Abstractions;
using ZEngine.Render;
using ZEngine.WebGPU;

namespace ZEngine.Tests;

/// <summary>
/// Render features (D32): passes at the three <see cref="RenderStage"/> places run where they were put, read what the
/// stage offers (scene color copy, depth, normal), cost nothing when absent, are timed and hot reload.
/// </summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class RenderFeatureTests(ITestOutputHelper output)
{
    private const int Width = 160;
    private const int Height = 96;

    // Forward: replaces the picture with (scene color r, depth, normal y), drawn over everything (z = 0, less-equal).
    private const string ForwardShader = """
        @fragment
        fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
            let c = vec2i(frag.xy);
            return vec4f(textureLoad(scene_color, c, 0).r, textureLoad(scene_depth, c, 0), textureLoad(gbuffer_normal, c, 0).y, 1.0);
        }
        """;

    private const string HalveShader = """
        @group(1) @binding(0) var scene_color: texture_2d<f32>;
        @fragment
        fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
            return textureLoad(scene_color, vec2i(frag.xy), 0) * 0.5;
        }
        """;

    private const string AddBlueShader = """
        @group(1) @binding(0) var scene_color: texture_2d<f32>;
        @fragment
        fn fs_main(@builtin(position) frag: vec4f) -> @location(0) vec4f {
            return textureLoad(scene_color, vec2i(frag.xy), 0) + vec4f(0.0, 0.0, BLUE, 0.0);
        }
        """;

    private static Scene Ground()
    {
        var scene = new Scene("render_feature_test");
        var material = scene.DefaultMaterialIndex();
        scene.Meshes.Add(BuiltinScenes.Box("ground", new Vector3(-8f, -0.1f, -8f), new Vector3(8f, 0f, 8f)));
        scene.Meshes.Add(BuiltinScenes.Box("pillar", new Vector3(-0.5f, 0f, -0.5f), new Vector3(0.5f, 2f, 0.5f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, Vector4.One, material));
        scene.Instances.Add(new MeshInstance(1, Matrix4x4.CreateRotationY(0.6f), Vector4.One, material));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(0.4f, -1f, -0.3f)), Vector3.One, 3f, 0f, 0f, 0f));
        scene.Camera = new CameraPose(new Vector3(0f, 2.5f, 7f), 0f, -0.3f);
        return scene;
    }

    private static RenderSettings Settings(bool taa = false) => new() { TaaEnabled = taa, WindStrength = 0f, BloomEnabled = false, FogEnabled = false, ProbeEnabled = false };

    [Fact]
    public void PassesRunAtTheirStagesAndReadWhatTheStageOffers()
    {
        var scene = Ground();
        var settings = Settings();
        var camera = scene.Camera!.Value;
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        float[] color, depth, normal;
        using (var plain = new Renderer(gpu, scene, target.Format, TextWriter.Null))
        {
            plain.Render(target, camera, settings, null);
            color = ReadHalf4(gpu, plain.Graph.Texture(FogApplyPass.Output));
            depth = GpuDrivenCullTests.ReadDepth(gpu, plain.Graph.Texture(RenderStages.Depth));
            normal = ReadHalf4(gpu, plain.Graph.Texture(RenderStages.Normal));
            Assert.Throws<KeyNotFoundException>(() => plain.Graph.Texture(RenderStages.SceneColor));
            Assert.DoesNotContain(plain.Graph.Passes, pass => pass is SceneColorCopyPass);
        }
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null, null, [new ThreeStages()]);
        var names = renderer.Graph.Passes.Select(pass => pass.Name).ToList();
        output.WriteLine(string.Join(" -> ", names));
        int At(string name) => names.IndexOf(name);
        var expected = new[] { "FogApply", "Water", "Particles", "SceneColorCopy.Forward", "test.forward", "SceneColorCopy.BeforeTaa", "test.halve", "Taa", "Smaa", "SceneColorCopy.AfterTaa", "test.blue", "BloomDown0" };
        Assert.All(expected, name => Assert.True(At(name) >= 0, $"no pass '{name}'"));
        Assert.Equal(expected, expected.OrderBy(At));
        Assert.Equal(At("Smaa") + 1, At("SceneColorCopy.AfterTaa"));
        Assert.Equal(At("FogApply") + 1, At("Water"));

        renderer.Render(target, camera, settings, null);
        Assert.Equal(0, gpu.ErrorCount);
        // TAA off: hdr.taa = blue(halve(forward)), so every stage ran in order on what the one before it drew.
        var result = ReadHalf4(gpu, renderer.Graph.Texture(TaaPass.Output));
        var worst = 0f;
        for (var i = 0; i < Width * Height; i++)
        {
            worst = MathF.Max(worst, MathF.Abs(result[i * 4] - color[i * 4] * 0.5f) / MathF.Max(1f, color[i * 4]));
            worst = MathF.Max(worst, MathF.Abs(result[i * 4 + 1] - depth[i] * 0.5f));
            worst = MathF.Max(worst, MathF.Abs(result[i * 4 + 2] - (normal[i * 4 + 1] * 0.5f + 0.25f)));
        }
        output.WriteLine($"largest difference: {worst}");
        Assert.True(worst < 2e-3f, $"largest difference {worst}");
        Assert.All(renderer.Graph.Passes.OfType<SceneColorCopyPass>(), copy => Assert.Equal(1, copy.Copies));
    }

    [Fact]
    public void TheSceneColorIsCopiedOnlyOnFramesAReaderDraws()
    {
        var scene = Ground();
        var settings = Settings();
        var feature = new Switchable();
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null, null, [feature]);
        var copy = renderer.Graph.Passes.OfType<SceneColorCopyPass>().Single();
        renderer.Render(target, scene.Camera!.Value, settings, null);
        Assert.Equal(0, copy.Copies);
        feature.On = true;
        renderer.Render(target, scene.Camera!.Value, settings, null);
        renderer.Render(target, scene.Camera!.Value, settings, null);
        feature.On = false;
        renderer.Render(target, scene.Camera!.Value, settings, null);
        Assert.Equal(2, copy.Copies);
        Assert.Equal(0, gpu.ErrorCount);
    }

    [Fact]
    public void FeaturePassesAllocateNothingPerFrameAndAreTimed()
    {
        var scene = Ground();
        var settings = Settings(true);
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null, null, [new ThreeStages()]);
        var camera = scene.Camera!.Value;
        for (var i = 0; i < 8; i++)
            renderer.Render(target, camera, settings, null);
        WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        var perFrame = ManagedAllocation.PerFrame(60, i =>
        {
            renderer.Render(target, camera, settings, null);
            WGPU.DevicePoll(gpu.Device, WGPU.WGPU_TRUE, null);
        });
        output.WriteLine($"managed allocation: {perFrame:F1} bytes/frame");
        Assert.Equal(0, gpu.ErrorCount);
        Assert.Equal(0.0, perFrame);
        // GPU timing (bench runs; its synchronous readback is not allocation-free): the game's passes and SMAA (off here)
        // get spans of their own, water and particles keep the timers they had.
        if (!renderer.EnableGpuTiming())
            return;
        for (var i = 0; i < 3; i++)
            renderer.Render(target, camera, settings, null);
        var spans = renderer.Graph.PassSpans!;
        Assert.Equal(["test.forward", "test.halve", "Smaa", "test.blue"], spans.Names);
        for (var i = 0; i < spans.Names.Count; i++)
        {
            if (spans.Names[i] == "Smaa")
                continue;
            output.WriteLine($"{spans.Names[i]}: {spans.Milliseconds[i]:F4} ms");
            Assert.True(spans.Milliseconds[i] > 0, $"{spans.Names[i]} was not timed");
        }
        Assert.Equal(0, gpu.ErrorCount);
    }

#if DEBUG
    [Fact]
    public void AFeatureShaderHotReloads()
    {
        var directory = Directory.CreateTempSubdirectory("zengine-feature-shader");
        var file = Path.Combine(directory.FullName, "test_feature.wgsl");
        try
        {
            ShaderLibrary.SourceDirectory = directory.FullName;
            File.WriteAllText(file, AddBlueShader.Replace("BLUE", "0.25"));
            var scene = Ground();
            var settings = Settings();
            using var gpu = GpuDevice.Create(null);
            using var target = new OffscreenTarget(gpu, Width, Height);
            using var renderer = new Renderer(gpu, scene, target.Format, TextWriter.Null, null, [new FromFile()]);
            renderer.Render(target, scene.Camera!.Value, settings, null);
            var before = ReadHalf4(gpu, renderer.Graph.Texture(TaaPass.Output));
            File.WriteAllText(file, AddBlueShader.Replace("BLUE", "0.75"));
            var rebuild = renderer.Graph.ReloadShaders(["test_feature.wgsl"]);
            Assert.Null(rebuild.Error);
            Assert.Equal(["test.file"], rebuild.Rebuilt);
            renderer.Render(target, scene.Camera!.Value, settings, null);
            var after = ReadHalf4(gpu, renderer.Graph.Texture(TaaPass.Output));
            // The pass reads the copy of hdr.taa and adds to it: the blue channel moves by exactly the change.
            for (var i = 0; i < Width * Height; i += 97)
                Assert.InRange(after[i * 4 + 2] - before[i * 4 + 2], 0.49f, 0.51f);
            Assert.Equal(0, gpu.ErrorCount);
        }
        finally
        {
            ShaderLibrary.SourceDirectory = null;
            directory.Delete(true);
        }
    }

    private sealed class FromFile : IRenderFeature
    {
        public string Name => "from file";

        public void AddPasses(RenderFeatureContext context) => context.Add(RenderStage.AfterTaa, () => new ScreenPass(context, "test.file", TaaPass.Output, null));
    }
#endif

    /// <summary>One pass at each place: forward replace, a halving pass before TAA, a blue offset after it.</summary>
    private sealed class ThreeStages : IRenderFeature
    {
        public string Name => "three stages";

        public void AddPasses(RenderFeatureContext context)
        {
            context.Add(RenderStage.AfterTaa, () => new ScreenPass(context, "test.blue", TaaPass.Output, AddBlueShader.Replace("BLUE", "0.25")));
            context.Add(RenderStage.BeforeTaa, () => new ScreenPass(context, "test.halve", FogApplyPass.Output, HalveShader));
            context.Add(RenderStage.Forward, () => new TestForward(context, ForwardShader));
        }
    }

    private sealed class Switchable : IRenderFeature
    {
        public bool On { get; set; }

        public string Name => "switchable";

        public void AddPasses(RenderFeatureContext context) => context.Add(RenderStage.Forward, () => new TestForward(context, ForwardShader, () => On));
    }

    private sealed class TestForward(RenderFeatureContext context, string shader, Func<bool>? active = null) : ForwardPass(context, "test.forward", new ForwardOptions(ForwardBlend.Replace, ReadsSceneColor: true))
    {
        protected override bool IsActive => active == null || active();

        protected override string Source(RenderGraph graph) => ForwardSource() + shader;

        protected override void Draw(WGPURenderPassEncoderImpl* pass, in PassContext context) => WGPU.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
    }

    /// <summary>A screen pass over a stage's color: reads the stage's copy, writes the color. Shader text inline, or test_feature.wgsl when null.</summary>
    private sealed class ScreenPass(RenderFeatureContext context, string name, string color, string? shader)
        : FullscreenPass(context.Scene, context.Shadows, name, [new PassInput(RenderStages.SceneColor, WGPUTextureSampleType.UnfilterableFloat)], color, RenderStages.ColorFormat)
    {
        protected override ReadOnlySpan<byte> Label => "test.screen"u8;

        protected override string Source(RenderGraph graph)
        {
            if (shader == null)
                return SceneSource("test_feature.wgsl");
            return SceneSource() + shader;
        }
    }

    /// <summary>An RGBA16Float texture as floats (4 per pixel).</summary>
    private static float[] ReadHalf4(GpuDevice gpu, GpuTexture texture)
    {
        var row = (uint)((texture.Width * 8 + 255) / 256 * 256);
        var bytes = (ulong)(row * texture.Height);
        var buffer = gpu.CreateBuffer("test.half4", bytes, WGPU.WGPUBufferUsage_MapRead | WGPU.WGPUBufferUsage_CopyDst);
        try
        {
            var encoder = WGPU.DeviceCreateCommandEncoder(gpu.Device, null);
            var source = new WGPUTexelCopyTextureInfo { texture = texture.Texture, aspect = WGPUTextureAspect.All };
            var destination = new WGPUTexelCopyBufferInfo { buffer = buffer, layout = new WGPUTexelCopyBufferLayout { bytesPerRow = row, rowsPerImage = (uint)texture.Height } };
            var extent = new WGPUExtent3D { width = (uint)texture.Width, height = (uint)texture.Height, depthOrArrayLayers = 1 };
            WGPU.CommandEncoderCopyTextureToBuffer(encoder, &source, &destination, &extent);
            var commands = WGPU.CommandEncoderFinish(encoder, null);
            WGPU.CommandEncoderRelease(encoder);
            WGPU.QueueSubmit(gpu.Queue, 1, &commands);
            WGPU.CommandBufferRelease(commands);
            Assert.True(WgpuUtil.MapReadSync(gpu.Instance, gpu.Device, buffer, 0, (nuint)bytes, out var message), message);
            var raw = new ReadOnlySpan<byte>(WGPU.BufferGetConstMappedRange(buffer, 0, (nuint)bytes), (int)bytes);
            var result = new float[texture.Width * texture.Height * 4];
            for (var y = 0; y < texture.Height; y++)
            {
                var halves = MemoryMarshal.Cast<byte, Half>(raw.Slice((int)(y * row), texture.Width * 8));
                for (var x = 0; x < texture.Width * 4; x++)
                    result[y * texture.Width * 4 + x] = (float)halves[x];
            }
            WGPU.BufferUnmap(buffer);
            return result;
        }
        finally
        {
            WGPU.BufferRelease(buffer);
        }
    }
}
