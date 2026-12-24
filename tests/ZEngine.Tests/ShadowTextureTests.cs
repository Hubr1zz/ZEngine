using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>CPU side of shadows, cookies and textures.</summary>
public sealed class ShadowTextureTests
{
    [Fact]
    public void PracticalSplitsIncreaseAndEndAtMaxDistance()
    {
        var splits = ShadowSetup.Splits(4, 0.05f, 40f, 0.7f);
        Assert.Equal(4, splits.Length);
        for (var i = 1; i < splits.Length; i++)
            Assert.True(splits[i] > splits[i - 1]);
        Assert.Equal(40f, splits[^1], 3);
        // lambda 0 = uniform
        Assert.Equal(10.0375f, ShadowSetup.Splits(4, 0.05f, 40f, 0f)[0], 3);
    }

    [Fact]
    public void SliceSphereContainsTheSliceCorners()
    {
        const float tanY = 0.57735f;
        const float tanX = tanY * 16f / 9f;
        var k2 = tanY * tanY + tanX * tanX;
        var (center, radius) = ShadowSetup.SliceSphere(3f, 9f, k2);
        foreach (var distance in (ReadOnlySpan<float>)[3f, 9f])
        {
            var corner = new Vector3(distance * tanX, distance * tanY, distance);
            Assert.True(Vector3.Distance(corner, new Vector3(0f, 0f, center)) <= radius + 1e-3f);
        }
    }

    [Fact]
    public void MainLightIsStrongestDirectionalAndLocalBudgetDropsWhatDoesNotFit()
    {
        var settings = new RenderSettings { ShadowLocalMaxLayers = 7 };
        Light[] lights =
        [
            new(LightType.Point, new Vector3(0f, 2f, 0f), -Vector3.UnitY, Vector3.One, 100f, 0f, 0f, 0f),
            new(LightType.Directional, Vector3.Zero, -Vector3.UnitY, Vector3.One, 1f, 0f, 0f, 0f),
            new(LightType.Directional, Vector3.Zero, -Vector3.UnitY, Vector3.One, 5f, 0f, 0f, 0f),
            new(LightType.Point, new Vector3(0f, 2f, 20f), -Vector3.UnitY, Vector3.One, 100f, 0f, 0f, 0f),
            new(LightType.Spot, new Vector3(0f, 2f, 30f), -Vector3.UnitY, Vector3.One, 100f, 0f, 0.3f, 0.5f),
        ];
        var frame = new ShadowFrame();
        var camera = new ShadowCamera(new CameraPose(Vector3.Zero, 0f, 0f), 60f, 1f, 0.05f);
        ShadowSetup.Compute(frame, lights, (new Vector3(-5f), new Vector3(5f)), settings, camera);

        Assert.Equal(2u, frame.Uniforms.MainLight);
        Assert.Equal(4, frame.CascadeCount);
        Assert.Equal(1u, frame.Lights[2].Shadowed);
        Assert.Equal(0u, frame.Lights[1].Shadowed);
        // Nearest point light takes 6 layers; the far point light no longer fits, the spot (1 layer) still does.
        Assert.Equal(1u, frame.Lights[0].Shadowed);
        Assert.Equal(0u, frame.Lights[0].ShadowLayer);
        Assert.Equal(0u, frame.Lights[3].Shadowed);
        Assert.Equal(1u, frame.Lights[4].Shadowed);
        Assert.Equal(6u, frame.Lights[4].ShadowLayer);
        Assert.Equal(7, frame.LocalLayerCount);
        Assert.Equal(1, frame.LocalLightsDropped);
        Assert.Equal(4 + 7, frame.Views.Count);
    }

    [Fact]
    public void LouverCookieHasOpennessFractionAndSoftEdges()
    {
        var pixels = Cookies.Louver(32f, 0.6f);
        var open = 0.0;
        for (var y = 0; y < Cookies.Size; y++)
            open += pixels[y * Cookies.Size * 4] / 255.0;
        Assert.Equal(0.6, open / Cookies.Size, 2);
        Assert.Equal(255, pixels[(5 * Cookies.Size) * 4]);
        Assert.Equal(0, pixels[(25 * Cookies.Size) * 4]);
        var edge = pixels[(19 * Cookies.Size) * 4];
        Assert.InRange(edge, 1, 254);
        Assert.Equal(0f, Cookies.LouverValue(10f, 32f, 0f));
        Assert.Equal(1f, Cookies.LouverValue(10f, 32f, 32f));
    }

    [Fact]
    public void MipChainEndsAtOnePixelAndAveragesInLinearSpace()
    {
        // 2x2 sRGB checker black/white: the linear average is 0.5, i.e. sRGB 188, not 128.
        byte[] pixels = [0, 0, 0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 0, 0, 0, 255];
        var image = TextureImage.FromRgba("checker", pixels, 2, 2, isSrgb: true);
        Assert.Equal(2, image.Mips.Count);
        Assert.Equal(4, image.Mips[1].Length);
        Assert.InRange(image.Mips[1][0], 187, 189);
        Assert.Equal(0.5f, image.AverageLinear.X, 2);
        Assert.Equal(11, TextureImage.MipCount(1024, 600));
    }

    [Fact]
    public void GeneratedTangentFollowsUAndHandedness()
    {
        Vector3[] positions = [new(0f, 0f, 0f), new(1f, 0f, 0f), new(0f, 1f, 0f)];
        Vector3[] normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];
        Vector2[] uvs = [new(0f, 1f), new(1f, 1f), new(0f, 0f)];
        var tangents = Mesh.GenerateTangents(positions, normals, uvs, [0, 1, 2]);
        Assert.Equal(1f, tangents[0].X, 4);
        // glTF v grows downward: the vertex at +Y has v = 0 (image top), and normal-map +Y (image up) must map to world
        // +Y, so bitangent = cross(n, t) * w = +Y: handedness +1.
        Assert.Equal(1f, tangents[0].W);
        var none = Mesh.GenerateTangents(positions, normals, null, [0, 1, 2]);
        Assert.Equal(new Vector4(1f, 0f, 0f, 1f), none[2]);
    }
}
