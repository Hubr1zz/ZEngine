using System.Diagnostics;
using System.Numerics;
using Xunit.Abstractions;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Voxelization and the hierarchical DDA of the real-time probes (D22), against the triangles they stand for.</summary>
public sealed class VoxelSceneTests(ITestOutputHelper output)
{
    internal static VoxelScene Voxelize(Scene scene, float size, TextWriter? log = null)
    {
        var materials = new VoxelMaterial[scene.Materials.Count];
        for (var i = 0; i < materials.Length; i++)
            materials[i] = new VoxelMaterial(0.5f, 0f, scene.Materials[i].Emissive);
        return VoxelScene.Build(TriangleBvh.Triangles(scene), materials, ProbeBaker.ProbeBounds(scene), size, log);
    }

    /// <summary>The rooms of <see cref="ProbeWallTests"/>, down to 5 cm walls, also turned: no ray from inside gets out, and it stops about where the triangle is.</summary>
    [Theory]
    [InlineData(0.3f, 0f, 0.25f)]
    [InlineData(0.05f, 0f, 0.25f)]
    [InlineData(0.05f, 0f, 0.125f)]
    [InlineData(0.05f, 0.6f, 0.25f)]
    [InlineData(0.05f, 0.6f, 0.125f)]
    public void RaysStopAtThinWalls(float wall, float turn, float size)
    {
        var rotation = Matrix4x4.CreateFromYawPitchRoll(turn, turn * 0.5f, 0f);
        var scene = ProbeWallTests.Room(new Vector3(0.4f, 0.3f, 0.35f), wall, rotation);
        var voxels = Voxelize(scene, size);
        var bvh = TriangleBvh.FromScene(scene);
        var (rays, missed, wrongSide) = (0, 0, 0);
        var errors = new List<float>();
        foreach (var origin in Points(rotation))
        {
            foreach (var direction in ProbeBaker.FibonacciSphere(256))
            {
                rays++;
                Assert.True(bvh.Intersect(origin, direction, 100f, out var expected));
                if (!voxels.Trace(origin, direction, 100f, false, out var hit))
                {
                    missed++;
                    continue;
                }
                errors.Add(MathF.Abs(hit.Distance - expected.Distance));
                wrongSide += hit.Front ? 0 : 1;
            }
        }
        errors.Sort();
        output.WriteLine($"{voxels.Voxels.Length} voxels, {voxels.Surfels.Length} surfels; {rays} rays, {missed} missed, {wrongSide} hit a back; error median {errors[errors.Count / 2]:F4} m, 99% {errors[errors.Count * 99 / 100]:F3} m");
        Assert.Equal(0, missed);
        // Boxes reach EdgeSlack too far, so right at an edge a ray may graze the side around the corner.
        Assert.True(wrongSide <= rays / 250, $"{wrongSide} of {rays} rays hit a back");
        Assert.True(errors[errors.Count * 95 / 100] < size, $"95% of the rays end within {errors[errors.Count * 95 / 100]} m of the triangle");
    }

    /// <summary>The top of a slab does not shadow itself or its neighbors, at any slope of slab and ray (within 1 m and away from its edges, where the sides reach EdgeSlack above it).</summary>
    [Fact]
    public void SurfacesDoNotShadowThemselves()
    {
        for (var turn = 0f; turn < 0.8f; turn += 0.07f)
        {
            var scene = new Scene("slab");
            scene.Meshes.Add(BuiltinScenes.Box("slab", new Vector3(-3f, -0.5f, -3f), new Vector3(3f, 0f, 3f)));
            var rotation = Matrix4x4.CreateFromYawPitchRoll(turn, turn, 0f);
            scene.Instances.Add(new MeshInstance(0, rotation, Vector4.One, scene.DefaultMaterialIndex()));
            var voxels = Voxelize(scene, 0.25f);
            for (var i = 0; i < voxels.Surfels.Length; i++)
            {
                var (position, normal) = voxels.Surface(i);
                var local = Vector3.Transform(position, Matrix4x4.Transpose(rotation));
                if (MathF.Abs(local.X) > 1.9f || MathF.Abs(local.Z) > 1.9f)
                    continue;
                foreach (var direction in ProbeBaker.FibonacciSphere(64))
                {
                    if (Vector3.Dot(direction, normal) < 0.02f)
                        continue;
                    Assert.False(voxels.Trace(position + normal * 2e-3f, direction, 1f, true, out var hit), $"turn {turn}: surfel at {position} facing {normal} is shadowed along {direction} after {hit.Distance} m");
                }
            }
        }
    }

    [Fact]
    public void TheSameSceneGivesTheSameVoxels()
    {
        var scene = ProbeWallTests.Room(Vector3.Zero, 0.2f, Matrix4x4.CreateRotationY(0.3f));
        var (a, b) = (Voxelize(scene, 0.25f), Voxelize(scene, 0.25f));
        Assert.Equal(a.Occupancy, b.Occupancy);
        Assert.Equal(a.Voxels, b.Voxels);
        Assert.Equal(a.Surfels, b.Surfels);
    }

    private static IEnumerable<Vector3> Points(Matrix4x4 rotation)
    {
        for (var x = 0.9f; x < 10.4f; x += 1.3f)
        {
            for (var y = 0.7f; y < 4.3f; y += 1.1f)
            {
                for (var z = 0.9f; z < 7.3f; z += 1.3f)
                {
                    if (x is > 2.1f and < 3.5f && y < 1.6f && z is > 2.6f and < 4.1f)
                        continue; // the crate
                    yield return Vector3.Transform(new Vector3(x, y, z), rotation);
                }
            }
        }
    }
}
