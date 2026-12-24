using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Shader-level check through the real pipeline (needs a GPU adapter).</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class GpuTests
{
    [Fact]
    public void TriangleCoversCenterAndLeavesCornersAtClearColor()
    {
        var settings = new RenderSettings();
        var result = Headless.Render(BuiltinScenes.Triangle(), 64, 64, settings);
        Assert.Equal(0, result.GpuErrors);

        var clear = ColorMath.ToDisplay(settings.ClearColor);
        foreach (var (x, y) in new[] { (0, 0), (63, 0), (0, 63), (63, 63) })
            AssertPixel(result, x, y, clear, tolerance: 1);

        var center = Pixel(result, 32, 32);
        var distance = Math.Abs(center.R - clear.R) + Math.Abs(center.G - clear.G) + Math.Abs(center.B - clear.B);
        Assert.True(distance > 30, $"center pixel {center} is too close to clear color {clear}");
    }

    /// <summary>The target of hidden window runs follows the window's size like the swap chain does.</summary>
    [Fact]
    public void AnOffscreenTargetCanBeResized()
    {
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, 64, 64);
        using var renderer = new Renderer(gpu, BuiltinScenes.Triangle(), target.Format, null, null);
        target.Resize(96, 48);
        using var readback = new Readback(gpu, target.Width, target.Height);
        Assert.True(renderer.Render(target, BuiltinScenes.Triangle().DefaultCamera(), new RenderSettings(), readback).Rendered);
        Assert.Equal((96, 48), (readback.Width, readback.Height));
        Assert.True(readback.Pixels.Distinct().Count() > 4, "the resized picture is empty");
        Assert.Equal(0, gpu.ErrorCount);
    }

    /// <summary>
    /// Ground + floating box + directional light straight down: the ground right under the box (visible below it from
    /// the camera) must be darker than ground far from the box.
    /// </summary>
    [Fact]
    public void BoxShadowsTheGroundBelowIt()
    {
        var scene = BuiltinScenes.ShadowBox();
        var settings = new RenderSettings();
        var result = Headless.Render(scene, 64, 64, settings);
        Assert.Equal(0, result.GpuErrors);
        Assert.True(result.ShadowLayers > 0, "no shadow layers rendered");

        var camera = scene.DefaultCamera();
        var viewProj = FlyCamera.View(camera) * Matrix4x4.CreatePerspectiveFieldOfView(settings.FovDegrees * ZEngine.Core.MathUtil.DegToRad, 1f, Renderer.NearPlane, 1000f);
        var under = Luminance(result, Project(viewProj, new Vector3(0f, 0f, 0f), 64));
        var far = Luminance(result, Project(viewProj, new Vector3(3f, 0f, 0f), 64));
        Assert.True(under + 20 < far, $"ground under the box ({under}) is not darker than far ground ({far})");
    }

    /// <summary>Palette plane (every stop #336699, soft ramp, own palette): the center pixel shows exactly the row color.</summary>
    [Fact]
    public void PalettePlaneShowsTheRowColor()
    {
        var result = Headless.Render(BuiltinScenes.PalettePlane(), 64, 64, new RenderSettings());
        Assert.Equal(0, result.GpuErrors);
        ZEngine.Core.OkLab.TryParseHex(BuiltinScenes.PalettePlaneHex, out var srgb);
        var expected = ((byte)MathF.Round(srgb.X * 255f), (byte)MathF.Round(srgb.Y * 255f), (byte)MathF.Round(srgb.Z * 255f));
        AssertPixel(result, 32, 32, expected, tolerance: 2);
    }

    /// <summary>t = 1 with a red albedo over a grey average: D21 texture detail pushes the palette color toward red.</summary>
    [Fact]
    public void TextureDetailShiftsTheColorTowardTheAlbedo()
    {
        var scene = BuiltinScenes.PalettePlane(1f, new Vector3(0.6f, 0.12f, 0.08f), new Vector3(0.2f));
        var result = Headless.Render(scene, 64, 64, new RenderSettings());
        Assert.Equal(0, result.GpuErrors);
        var (r, g, b) = Pixel(result, 32, 32);
        Assert.True(r > 0x33 + 20, $"red {r:X2} did not rise above 33 (pixel {r:X2}{g:X2}{b:X2})");
        Assert.True(b < 0x99 - 20, $"blue {b:X2} did not fall below 99 (pixel {r:X2}{g:X2}{b:X2})");
    }

    /// <summary>
    /// Froxel fog on the fog plane (wall #336699 50 m away): light exposure 0 and no probes, so only the light.ambient
    /// floor lights a uniform medium (fog row #808080 = white hue). Center pixel = wall x T + S with
    /// T = e^(−σ (d − froxel.near)), S = albedo x luminance(ambient) x (1 − T), within 3/255.
    /// </summary>
    [Fact]
    public void FogPlaneIsWallTimesTransmittancePlusAmbientInscatter()
    {
        var settings = new RenderSettings { FogEnabled = true, FogDensity = 0.02f, FogHeightDensity = 0f, FogMax = 1f, Exposure = 0f, BloomEnabled = false };
        var result = Headless.Render(BuiltinScenes.FogPlane(), 64, 64, settings);
        Assert.Equal(0, result.GpuErrors);
        ZEngine.Core.OkLab.TryParseHex(BuiltinScenes.PalettePlaneHex, out var wallSrgb);
        var wall = ZEngine.Core.OkLab.SrgbToLinear(wallSrgb);
        var t = MathF.Exp(-settings.FogDensity * (50f - settings.FroxelNear));
        var s = settings.FogAlbedo * settings.FogInscatterScale * ColorMath.Luminance(settings.Ambient) * (1f - t);
        var expected = ColorMath.ToDisplay(wall * t + new Vector3(s));
        AssertPixel(result, 32, 32, expected, tolerance: 3);
    }

    /// <summary>fog.enabled = 0: the fog plane shows the plain wall color.</summary>
    [Fact]
    public void FogPlaneWithoutFogShowsTheWallColor()
    {
        var result = Headless.Render(BuiltinScenes.FogPlane(), 64, 64, new RenderSettings());
        Assert.Equal(0, result.GpuErrors);
        ZEngine.Core.OkLab.TryParseHex(BuiltinScenes.PalettePlaneHex, out var srgb);
        AssertPixel(result, 32, 32, ((byte)MathF.Round(srgb.X * 255f), (byte)MathF.Round(srgb.Y * 255f), (byte)MathF.Round(srgb.Z * 255f)), tolerance: 2);
    }

    /// <summary>
    /// D35: the fog plane's wall as an emissive surface. Kind lamp is fogged like any surface (color x T + S, same medium
    /// as <see cref="FogPlaneIsWallTimesTransmittancePlusAmbientInscatter"/>); kind sky keeps its color.
    /// </summary>
    [Fact]
    public void EmissiveLampIsFoggedAndSkyIsNot()
    {
        var color = new Vector3(0.8f, 0.5f, 0.2f);
        var settings = new RenderSettings { FogEnabled = true, FogDensity = 0.02f, FogHeightDensity = 0f, FogMax = 1f, Exposure = 0f, BloomEnabled = false };
        HeadlessResult Render(EmissiveKind kind)
        {
            var scene = BuiltinScenes.FogPlane();
            scene.Materials[0] = scene.Materials[0] with { Emissive = true, EmissiveColor = color, EmissiveKind = kind };
            return Headless.Render(scene, 64, 64, settings);
        }

        var lamp = Render(EmissiveKind.Lamp);
        Assert.Equal(0, lamp.GpuErrors);
        var t = MathF.Exp(-settings.FogDensity * (50f - settings.FroxelNear));
        var s = settings.FogAlbedo * settings.FogInscatterScale * ColorMath.Luminance(settings.Ambient) * (1f - t);
        AssertPixel(lamp, 32, 32, ColorMath.ToDisplay(color * t + new Vector3(s)), tolerance: 3);

        var sky = Render(EmissiveKind.Sky);
        Assert.Equal(0, sky.GpuErrors);
        AssertPixel(sky, 32, 32, ColorMath.ToDisplay(color), tolerance: 3);
        Assert.True(ColorMath.ToDisplay(color).R - ColorMath.ToDisplay(color * t + new Vector3(s)).R > 40, "the fog should dim the lamp clearly");
    }

    /// <summary>
    /// Froxel fog on the shadow box (sun with cascades): renders without errors, and the background rows at the top of
    /// the frame (rays through 80 m of sunlit air) brighten.
    /// </summary>
    [Fact]
    public void FroxelFogLightsTheAirAboveTheShadowBox()
    {
        var plain = Headless.Render(BuiltinScenes.ShadowBox(), 96, 64, new RenderSettings { BloomEnabled = false });
        var settings = new RenderSettings { FogEnabled = true, FogDensity = 0.05f, FogHeightDensity = 0f, BloomEnabled = false };
        var lit = Headless.Render(BuiltinScenes.ShadowBox(), 96, 64, settings);
        Assert.Equal(0, plain.GpuErrors);
        Assert.Equal(0, lit.GpuErrors);
        long plainSum = 0;
        long litSum = 0;
        for (var y = 0; y < 4; y++)
        {
            for (var x = 0; x < 96; x++)
            {
                plainSum += Luminance(plain, (x, y));
                litSum += Luminance(lit, (x, y));
            }
        }
        Assert.True(litSum > plainSum + 96 * 4 * 5, $"froxel fog did not light the air above the scene ({litSum} vs {plainSum})");
    }

    /// <summary>
    /// Bloom on a small white emissive square in the middle of a black 256x256 frame (3 levels): the halo is symmetric,
    /// the square keeps at least its value, pixels next to it brighten and the far corners stay black.
    /// </summary>
    [Fact]
    public void BloomOfASmallEmissiveSquareIsSymmetricAndLocal()
    {
        var scene = new Scene("bloomdot");
        scene.Materials.Add(new Material("glow", 0, 0f, Vector3.One, true) { EmissiveColor = Vector3.One });
        scene.Meshes.Add(BuiltinScenes.Box("glow", new Vector3(-0.355f, -0.355f, -10.1f), new Vector3(0.355f, 0.355f, -10f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, Vector4.One, 0));
        scene.Camera = new CameraPose(Vector3.Zero, 0f, 0f);
        var plain = Headless.Render(scene, 256, 256, new RenderSettings { ClearColor = Vector3.Zero, BloomEnabled = false });
        var bloom = Headless.Render(scene, 256, 256, new RenderSettings { ClearColor = Vector3.Zero, BloomEnabled = true, BloomMips = 3, BloomIntensity = 0.5f });
        Assert.Equal(0, plain.GpuErrors);
        Assert.Equal(0, bloom.GpuErrors);
        Assert.True(Luminance(bloom, (128, 128)) >= Luminance(plain, (128, 128)));
        Assert.Equal(0, Luminance(plain, (140, 128)));
        Assert.True(Luminance(bloom, (140, 128)) > 0, "no halo next to the square");
        foreach (var offset in new[] { 0, 4, 10, 20, 30 })
        {
            var right = Pixel(bloom, 136 + offset, 128);
            var left = Pixel(bloom, 119 - offset, 128);
            var below = Pixel(bloom, 128, 136 + offset);
            var above = Pixel(bloom, 128, 119 - offset);
            Assert.True(Math.Abs(right.R - left.R) <= 2 && Math.Abs(below.R - above.R) <= 2 && Math.Abs(right.R - below.R) <= 2, $"asymmetric halo at offset {offset}: right {right}, left {left}, below {below}, above {above}");
        }
        foreach (var (x, y) in new[] { (0, 0), (255, 0), (0, 255), (255, 255) })
            AssertPixel(bloom, x, y, (0, 0, 0), tolerance: 0);
    }

    /// <summary>DamagedHelmet: textures decode, upload with mips and render without errors; the image shows texture detail.</summary>
    [HelmetFact]
    public void DamagedHelmetRendersWithTextures()
    {
        var scene = GltfLoader.Load(HelmetFactAttribute.HelmetPath, TextWriter.Null);
        Assert.True(scene.Textures.Count >= 3, $"expected baseColor/normal/occlusion textures, got {scene.Textures.Count}");
        var material = scene.Materials[0];
        Assert.True(material.BaseColorTexture >= 0 && material.NormalTexture >= 0 && material.OcclusionTexture >= 0);
        Assert.False(material.Emissive);
        Assert.True(scene.Textures[material.BaseColorTexture].IsSrgb);
        Assert.False(scene.Textures[material.NormalTexture].IsSrgb);

        var result = Headless.Render(scene, 96, 96);
        Assert.Equal(0, result.GpuErrors);
        var colors = new HashSet<int>();
        for (var y = 32; y < 64; y++)
        {
            for (var x = 32; x < 64; x++)
            {
                // The built-in palette is grey, so count full 8-bit values (texture luminance and normals still vary).
                var (r, g, b) = Pixel(result, x, y);
                colors.Add(r << 16 | g << 8 | b);
            }
        }
        Assert.True(colors.Count > 40, $"center region has only {colors.Count} distinct colors (textures missing?)");
    }

    /// <summary>
    /// D35 lit: an albedo under an orange light shows albedo x (1 - exp(-(light + ambient floor) x light_scale)) per
    /// channel (ShadingMath.Lit), not the palette row color.
    /// </summary>
    [Fact]
    public void LitMaterialShowsAlbedoTimesColoredLight()
    {
        var albedo = new Vector3(0.6f, 0.4f, 0.2f);
        var lightColor = new Vector3(1f, 0.5f, 0.1f);
        var scene = BuiltinScenes.PalettePlane(0f, albedo);
        scene.Materials[0] = scene.Materials[0] with { Shading = ShadingModel.Lit };
        scene.Lights[0] = scene.Lights[0] with { Color = lightColor, Intensity = 1.5f };
        var settings = new RenderSettings { BloomEnabled = false };
        var result = Headless.Render(scene, 64, 64, settings);
        Assert.Equal(0, result.GpuErrors);
        var light = lightColor * (1.5f * settings.Exposure) + new Vector3(ColorMath.Luminance(settings.Ambient));
        AssertPixel(result, 32, 32, ColorMath.ToDisplay(ShadingMath.Lit(albedo, light, settings.PaletteLightScale)), tolerance: 3);
    }

    /// <summary>
    /// D35: a = 1, t = 1 over a black-to-white row. Under a strong light the pixel is the albedo; under a weaker light it
    /// is the albedo x the row's shading k (ShadingMath.PaletteSurface), where the D21 formula showed the unlit albedo.
    /// </summary>
    [Fact]
    public void CoefficientAKeepsTheRowShading()
    {
        var albedo = new Vector3(0.6f, 0.4f, 0.2f);
        var row = new PaletteRow("ramp", 0, false, [new PaletteStop(0f, Vector3.Zero), new PaletteStop(1f, Vector3.One)], Vector3.One, 0, 0f);
        var settings = new RenderSettings { BloomEnabled = false };
        HeadlessResult Render(float intensity)
        {
            var scene = BuiltinScenes.PalettePlane(1f, albedo);
            scene.Materials[0] = scene.Materials[0] with { CoeffA = 1f };
            scene.Lights[0] = scene.Lights[0] with { Intensity = intensity };
            scene.PaletteOpen = new Palette("ramp", [row]);
            scene.PaletteClosed = scene.PaletteOpen;
            return Headless.Render(scene, 64, 64, settings);
        }

        var bright = Render(20f);
        Assert.Equal(0, bright.GpuErrors);
        AssertPixel(bright, 32, 32, ColorMath.ToDisplay(albedo), tolerance: 3);

        var dim = Render(1f);
        var x = 1f - MathF.Exp(-(settings.Exposure + ColorMath.Luminance(settings.Ambient)) * settings.PaletteLightScale);
        var paletteLab = row.SampleOkLab(x * x * (3f - 2f * x));
        var k = ShadingMath.RowLightRatio(paletteLab.X, row.SampleOkLab(1f).X);
        var albedoLab = ZEngine.Core.OkLab.FromLinearSrgb(albedo);
        var expected = ColorMath.ToDisplay(ZEngine.Core.OkLab.GamutClip(ShadingMath.PaletteSurface(paletteLab, k, albedoLab, albedoLab, 1f, 1f)));
        AssertPixel(dim, 32, 32, expected, tolerance: 3);
        Assert.True(expected.R + 40 < ColorMath.ToDisplay(albedo).R, $"the weaker light should darken the pixel clearly (expected {expected})");
    }

    private static (int X, int Y) Project(Matrix4x4 viewProj, Vector3 world, int size)
    {
        var clip = Vector4.Transform(new Vector4(world, 1f), viewProj);
        var x = (clip.X / clip.W * 0.5f + 0.5f) * size;
        var y = (0.5f - clip.Y / clip.W * 0.5f) * size;
        return ((int)x, (int)y);
    }

    private static int Luminance(HeadlessResult result, (int X, int Y) at)
    {
        var (r, g, b) = Pixel(result, at.X, at.Y);
        return (r * 2126 + g * 7152 + b * 722) / 10000;
    }

    private static (byte R, byte G, byte B) Pixel(HeadlessResult result, int x, int y)
    {
        var i = (y * result.Width + x) * 4;
        return (result.Pixels[i], result.Pixels[i + 1], result.Pixels[i + 2]);
    }

    private static void AssertPixel(HeadlessResult result, int x, int y, (byte R, byte G, byte B) expected, int tolerance)
    {
        var actual = Pixel(result, x, y);
        var ok = Math.Abs(actual.R - expected.R) <= tolerance && Math.Abs(actual.G - expected.G) <= tolerance && Math.Abs(actual.B - expected.B) <= tolerance;
        Assert.True(ok, $"pixel ({x},{y}) = {actual}, expected {expected}");
    }
}

/// <summary>Skips when .cache/samples/DamagedHelmet.glb is missing (download with tools/fetch-samples.ps1).</summary>
public sealed class HelmetFactAttribute : FactAttribute
{
    public static string HelmetPath { get; } = Path.Combine(FindRoot(), ".cache", "samples", "DamagedHelmet.glb");

    public HelmetFactAttribute()
    {
        if (!File.Exists(HelmetPath))
            Skip = $"{HelmetPath} not found: run tools/fetch-samples.ps1 to download the Khronos sample";
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ZEngine.slnx")))
                return directory.FullName;
        }
        return AppContext.BaseDirectory;
    }
}
