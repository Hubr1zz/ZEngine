using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Layer 1 base textures: the cavity vertex channel and the texture import policy.</summary>
public sealed class BaseLayerTests
{
    private static readonly Vector3[] Positions = [Vector3.Zero, Vector3.UnitX, Vector3.UnitY];
    private static readonly Vector3[] Normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];

    [Fact]
    public void CavityIsWrittenAfterTheColorAndClamped()
    {
        var mesh = Mesh.Create("tri", Positions, Normals, null, null, null, [0, 1, 2], [0.25f, 2f, -1f]);
        Assert.Equal(15, Mesh.CavityOffset / sizeof(float));
        Assert.Equal(0.25f, mesh.Vertices[15]);
        Assert.Equal(1f, mesh.Vertices[Mesh.FloatsPerVertex + 15]);
        Assert.Equal(0f, mesh.Vertices[2 * Mesh.FloatsPerVertex + 15]);
    }

    [Fact]
    public void MissingCavityMeansOpen()
    {
        var mesh = Mesh.Create("tri", Positions, Normals, null, null, null, [0, 1, 2]);
        for (var i = 0; i < mesh.VertexCount; i++)
            Assert.Equal(0f, mesh.Vertices[i * Mesh.FloatsPerVertex + 15]);
    }

    [Theory]
    [InlineData(TextureUsage.Color, TextureFormat.Rgba8UnormSrgb, true)]
    [InlineData(TextureUsage.Normal, TextureFormat.Rgba8Unorm, false)]
    [InlineData(TextureUsage.Data, TextureFormat.Rgba8Unorm, false)]
    public void ImportPolicyPicksTheFormatFromTheUsage(TextureUsage usage, TextureFormat format, bool srgb)
    {
        var image = TextureImage.FromRgba("t", [128, 128, 255, 255], 1, 1, usage);
        Assert.Equal(format, image.Format);
        Assert.Equal(srgb, image.IsSrgb);
        Assert.Equal(usage, image.Usage);
    }

    [Fact]
    public void BoolOverloadKeepsItsMeaning()
    {
        Assert.Equal(TextureUsage.Color, TextureImage.FromRgba("c", [0, 0, 0, 255], 1, 1, isSrgb: true).Usage);
        Assert.Equal(TextureUsage.Data, TextureImage.FromRgba("d", [0, 0, 0, 255], 1, 1, isSrgb: false).Usage);
    }
}
