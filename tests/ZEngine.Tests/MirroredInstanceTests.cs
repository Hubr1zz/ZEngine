using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Instances whose transform mirrors them (an odd number of negative scales) are lit like the others.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class MirroredInstanceTests(ITestOutputHelper output)
{
    private const int Width = 320;
    private const int Height = 180;

    /// <summary>A normal map of one texel that tilts the normal along +u and up the picture.</summary>
    private static readonly Vector3 _tilt = Vector3.Normalize(new Vector3(0.45f, 0.5f, 0.75f));

    /// <summary>
    /// A turned box and a square seen from behind, and on the other side of the plane x = 0 the same two mirrored. Camera
    /// and light lie in that plane, so the right half of the picture must be the left half mirrored.
    /// </summary>
    private static Scene Pair(bool doubleSided, bool hasLods, Vector3 normal)
    {
        var scene = new Scene("mirrored") { Camera = new CameraPose(new Vector3(0f, 0.8f, 4.5f), 0f, -0.15f) };
        var row = new PaletteRow("wall", 0, false, [new PaletteStop(0f, new Vector3(0.1f)), new PaletteStop(1f, new Vector3(0.95f))], new Vector3(0.5f), 0, 0f);
        scene.PaletteOpen = scene.PaletteClosed = new Palette("test", [row]);
        var texel = (normal * 0.5f + new Vector3(0.5f)) * 255f;
        scene.Textures.Add(TextureImage.FromRgba("normal", [(byte)MathF.Round(texel.X), (byte)MathF.Round(texel.Y), (byte)MathF.Round(texel.Z), 255], 1, 1, isSrgb: false));
        scene.Materials.Add(new Material("wall", 0, 0f, Vector3.One, false) { DoubleSided = doubleSided, NormalTexture = 0 });
        scene.Meshes.Add(BuiltinScenes.Box("box", new Vector3(-0.5f), new Vector3(0.5f)));
        var whole = BuiltinScenes.Box("whole", new Vector3(-0.4f, -0.5f, -0.1f), new Vector3(0.4f, 0.5f, 0f));
        // Of the thin box only the triangles that face -Z, away from the camera.
        var back = whole.Indices.Chunk(3).Where(corner => whole.Vertices[(int)corner[0] * Mesh.FloatsPerVertex + 5] < -0.5f).SelectMany(corner => corner).ToArray();
        scene.Meshes.Add(new Mesh("back", whole.Vertices, back));
        if (hasLods)
        {
            LodModels.With(scene.Meshes[0], BuiltinScenes.Box("box 1", new Vector3(-0.5f), new Vector3(0.5f)));
            LodModels.With(scene.Meshes[1], new Mesh("back 1", whole.Vertices, back));
        }
        var turn = Matrix4x4.CreateFromYawPitchRoll(0.6f, 0.3f, 0.2f);
        Matrix4x4[] places = [turn * Matrix4x4.CreateTranslation(-0.85f, 0f, 0f), Matrix4x4.CreateRotationY(0.3f) * Matrix4x4.CreateTranslation(-2.2f, 0f, 0f)];
        for (var mesh = 0; mesh < places.Length; mesh++)
        {
            scene.Instances.Add(new MeshInstance(mesh, places[mesh], Vector4.One, 0));
            scene.Instances.Add(new MeshInstance(mesh, places[mesh] * Matrix4x4.CreateScale(-1f, 1f, 1f), Vector4.One, 0));
        }
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(0f, -0.7f, -1f)), Vector3.One, 1f, 0f, 0f, 0f));
        return scene;
    }

    private static byte[] Picture(bool doubleSided, bool hasLods, Vector3 normal, DebugView view)
    {
        var settings = new RenderSettings { BloomEnabled = false, AoStrength = 0f, DebugView = view, ClearColor = new Vector3(0f, 0f, 1f) };
        var result = Headless.Render(Pair(doubleSided, hasLods, normal), Width, Height, settings);
        Assert.Equal(0, result.GpuErrors);
        return result.Pixels;
    }

    /// <summary>One- and two-sided, with every fragment entry of geometry.wgsl: fs_main, fs_fade (levels of detail) and fs_level (debug.view = lod).</summary>
    [Theory]
    [InlineData(false, false, DebugView.None)]
    [InlineData(true, false, DebugView.None)]
    [InlineData(false, true, DebugView.None)]
    [InlineData(true, true, DebugView.None)]
    [InlineData(true, true, DebugView.Lod)]
    public void TheyAreLitLikeTheirCounterparts(bool doubleSided, bool hasLods, DebugView view)
    {
        var flat = Picture(doubleSided, hasLods, Vector3.UnitZ, view);
        var bumpy = Picture(doubleSided, hasLods, _tilt, view);
        var (flatOff, flatCovered) = Asymmetry(flat);
        var (bumpyOff, bumpyCovered) = Asymmetry(bumpy);
        var tilted = Enumerable.Range(0, Width * Height).Count(i => Math.Abs(flat[i * 4] - bumpy[i * 4]) > 8);
        output.WriteLine($"differing from the counterpart: flat {flatOff} of {flatCovered}, with a normal map {bumpyOff} of {bumpyCovered}; the normal map changes {tilted}");
        Assert.True(flatCovered > 2000 && tilted > flatCovered / 4, "the scene does not show what the test is about");
        Assert.True(flatOff < flatCovered / 100, $"{flatOff} of {flatCovered} pixels differ");
        Assert.True(bumpyOff < bumpyCovered / 100, $"with a normal map {bumpyOff} of {bumpyCovered} pixels differ");
    }

    // Pixels of the left half that are not the blue background, and how many of them differ from their mirror image.
    private static (int Off, int Covered) Asymmetry(byte[] pixels)
    {
        var (off, covered) = (0, 0);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width / 2; x++)
            {
                var left = (y * Width + x) * 4;
                var right = (y * Width + Width - 1 - x) * 4;
                if (pixels[left + 2] > pixels[left] + 80 && pixels[right + 2] > pixels[right] + 80)
                    continue;
                covered++;
                if (Math.Abs(pixels[left] - pixels[right]) > 8)
                    off++;
            }
        }
        return (off, covered);
    }
}

/// <summary>The light bakes and the voxels take the outside of a mirrored instance for its front too.</summary>
public sealed class MirroredBakeTests
{
    /// <summary>A floor and a one-sided box that is its own mirror image, so mirroring the instance must change nothing.</summary>
    private static Scene Yard(bool isMirrored)
    {
        var scene = new Scene("yard");
        var material = scene.DefaultMaterialIndex();
        var world = isMirrored ? Matrix4x4.CreateScale(-1f, 1f, 1f) : Matrix4x4.Identity;
        scene.Meshes.Add(BuiltinScenes.Box("floor", new Vector3(-4.3f, -0.4f, -4.3f), new Vector3(4.3f, 0f, 4.3f)));
        scene.Meshes.Add(BuiltinScenes.Box("box", new Vector3(-1.3f, 0f, -1.3f), new Vector3(1.3f, 2.6f, 1.3f)));
        scene.Instances.Add(new MeshInstance(0, world, Vector4.One, material));
        scene.Instances.Add(new MeshInstance(1, world, Vector4.One, material));
        scene.Lights.Add(new Light(LightType.Point, new Vector3(0f, 4f, 3f), -Vector3.UnitY, Vector3.One, 40f, 14f, 0f, 0.7f));
        return scene;
    }

    [Fact]
    public void TheirTrianglesFaceOutward()
    {
        var scene = Yard(true);
        scene.Instances.RemoveAt(0);
        var triangles = TriangleBvh.Triangles(scene);
        Assert.Equal(12, triangles.Count);
        foreach (var triangle in triangles)
        {
            var normal = Vector3.Cross(triangle.B - triangle.A, triangle.C - triangle.A);
            Assert.True(Vector3.Dot(normal, (triangle.A + triangle.B + triangle.C) / 3f - new Vector3(0f, 1.3f, 0f)) > 0f, $"{triangle} faces inward");
        }
    }

    [Fact]
    public void TheProbesAroundThemAreTheSame()
    {
        var settings = ProbeWallTests.Settings(1f);
        var plain = ProbeBaker.Bake(Yard(false), settings);
        var mirrored = ProbeBaker.Bake(Yard(true), settings);
        Assert.Equal(plain.Count, mirrored.Count);
        var valid = 0;
        for (var i = 0; i < plain.Count; i++)
        {
            Assert.True(plain.IsValid(i) == mirrored.IsValid(i), $"probe at {plain.Position(i)}: valid {plain.IsValid(i)}, mirrored {mirrored.IsValid(i)}");
            if (!plain.IsValid(i))
                continue;
            valid++;
            var (expected, got) = (ProbeVolume.MeanRadiance(plain.Sky.AsSpan(i * ProbeVolume.Coefficients)), ProbeVolume.MeanRadiance(mirrored.Sky.AsSpan(i * ProbeVolume.Coefficients)));
            Assert.True(MathF.Abs(expected - got) <= 0.02f * expected + 1e-4f, $"probe at {plain.Position(i)}: sky {expected}, mirrored {got}");
        }
        Assert.InRange(valid, 20, plain.Count - 1);
    }
}
