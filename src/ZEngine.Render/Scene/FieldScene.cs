using System.Numerics;
using ZEngine.Core.Scenes;

namespace ZEngine.Render;

/// <summary>
/// A scripted presentation mover (S5): a ball rolling on the field along a circle, driven by the render clock. It only
/// disturbs presentation (grass displacement, water); the game feeds its own movers through
/// <see cref="Renderer.SetMovers"/> instead. Position at time t: centre + radius x (cos, sin)(2π t / period + phase), on
/// the ground plus the ball radius.
/// </summary>
public readonly record struct ScriptedMover(int Instance, float Radius, Vector2 Center, float PathRadius, float PeriodSeconds, float Phase)
{
    public Vector3 PositionAt(float seconds, FieldGrid? ground)
    {
        var angle = MathF.Tau * seconds / MathF.Max(PeriodSeconds, 0.01f) + Phase;
        var x = Center.X + PathRadius * MathF.Cos(angle);
        var z = Center.Y + PathRadius * MathF.Sin(angle);
        var y = ground?.Sample(x, z) ?? 0f;
        return new Vector3(x, y + Radius, z);
    }
}

/// <summary>
/// Builds the field of a scene (S5 test scenes such as the meadow) from its components: the <see cref="HeightfieldComponent"/>
/// ground mesh, GPU grass, an interactive shallow-water patch and scripted movers. Materials are named
/// <c>field_ground</c>, <c>field_grass</c>, <c>field_mover</c> and <c>field_water</c> (all four exist when there is a field);
/// the scene's <c>.materials</c> file maps them to palette rows. The ground mesh vertices sit on the height samples.
/// </summary>
public static class FieldScene
{
    public const string GroundMaterial = "field_ground";
    public const string GrassMaterial = "field_grass";
    public const string MoverMaterial = "field_mover";
    public const string WaterMaterial = "field_water";

    /// <summary>Adds the field of <paramref name="source"/> to <paramref name="scene"/>; does nothing without a heightfield.</summary>
    internal static void Add(Scene scene, ComposedScene source, Func<string, string> resolve, TextWriter log)
    {
        if (source.Single<HeightfieldComponent>() is not { } heightfield)
        {
            RefuseWithoutField<GrassComponent>(source);
            RefuseWithoutField<WaterComponent>(source);
            RefuseWithoutField<MoverComponent>(source);
            return;
        }
        var (entity, field) = heightfield;
        if (entity.IsTurned || entity.WorldExtent(Vector3.One) != Vector3.One)
            throw new FormatException($"{entity.Id}: a heightfield cannot be rotated or scaled");
        var min = new Vector2(entity.Position.X, entity.Position.Z) - new Vector2(field.Size * 0.5f);
        var ground = LoadGrid(resolve(field.HeightMap), min, field.Size, (r, g) => entity.Position.Y + field.HeightMin + (r * 256 + g) / 65535f * (field.HeightMax - field.HeightMin), scene);
        scene.Field = ground;

        var firstMaterial = scene.Materials.Count;
        var grass = source.Single<GrassComponent>();
        scene.Materials.Add(new Material(GroundMaterial, 0, 0f, Vector3.One, false));
        // Foliage: wrap lighting and translucency like the dressing cards, outside the probe bake (grass has no mesh).
        scene.Materials.Add(new Material(GrassMaterial, 0, 0f, Vector3.One, false) { DoubleSided = true, Foliage = true, Wrap = grass?.Component.Wrap ?? 0f, Wind = grass?.Component.Wind ?? 0f, CastsShadows = false });
        scene.Materials.Add(new Material(MoverMaterial, 0, 0f, Vector3.One, false));
        scene.Materials.Add(new Material(WaterMaterial, 0, 0f, Vector3.One, false) { CastsShadows = false });
        scene.Meshes.Add(GroundMesh(ground));
        scene.Instances.Add(new MeshInstance(scene.Meshes.Count - 1, Matrix4x4.Identity, Vector4.One, firstMaterial));
        if (grass != null)
            scene.Grass = LoadGrass(grass.Value.Entity, grass.Value.Component, resolve, ground, scene, firstMaterial + 1);
        if (source.Single<WaterComponent>() is var (waterEntity, water))
            scene.Water = new WaterPatch(new Vector2(waterEntity.Position.X, waterEntity.Position.Z), water.Size, water.Resolution, waterEntity.Position.Y, ground);

        var movers = source.Each<MoverComponent>().ToArray();
        if (movers.Length > 0)
            scene.Meshes.Add(Sphere("field.mover", 16, 12));
        foreach (var (moverEntity, mover) in movers)
        {
            scene.Instances.Add(new MeshInstance(scene.Meshes.Count - 1, Matrix4x4.CreateScale(mover.Radius), Vector4.One, firstMaterial + 2));
            scene.Movers.Add(new ScriptedMover(scene.Instances.Count - 1, mover.Radius, new Vector2(moverEntity.Position.X, moverEntity.Position.Z), mover.PathRadius, mover.Period, mover.Phase));
        }
        var grassText = scene.Grass == null ? "no grass" : $"grass {scene.Grass.Blades.Grid}² candidates per chunk, ring {scene.Grass.RingSize}x{scene.Grass.RingSize}";
        var waterText = scene.Water == null ? "no water" : $"water {scene.Water.Size} m / {scene.Water.Resolution}²";
        log.WriteLine($"field: {field.Size} m, ground {ground.Width}x{ground.Height} samples, {grassText}, {waterText}, {movers.Length} mover(s)");
    }

    private static void RefuseWithoutField<T>(ComposedScene source) where T : struct
    {
        if (source.Each<T>().FirstOrDefault() is { Entity: { } entity })
            throw new FormatException($"{entity.Id}: '{source.Registry.Get<T>().Id}' needs a heightfield in the scene");
    }

    private static GrassField LoadGrass(ComposedEntity entity, GrassComponent grass, Func<string, string> resolve, FieldGrid ground, Scene scene, int material)
    {
        if (grass.Ring % 2 == 0)
            throw new FormatException($"{entity.Id}: grass.ring must be odd");
        var densityPath = resolve(grass.DensityMap);
        var density = LoadGrid(densityPath, ground.Min, ground.Size, (r, _) => r / 255f, scene);
        var dryness = LoadGrid(densityPath, ground.Min, ground.Size, (_, g) => g / 255f, null);
        var blades = new GrassBlades(grass.Grid, grass.HeightMin, grass.HeightMax, grass.Width, grass.Bend, material);
        return new GrassField(ground, density, dryness, blades, grass.Ring);
    }

    private static FieldGrid LoadGrid(string path, Vector2 min, float size, Func<int, int, float> value, Scene? hashInto)
    {
        var bytes = File.ReadAllBytes(path);
        hashInto?.AppendSource(bytes);
        var image = TextureImage.Decode(Path.GetFileName(path), bytes, TextureUsage.Data);
        if (image.Width < 2 || image.Height < 2)
            throw new FormatException($"{path}: needs at least 2 x 2 samples");
        var rgba = image.Mips[0];
        var values = new float[image.Width * image.Height];
        for (var i = 0; i < values.Length; i++)
            values[i] = value(rgba[i * 4], rgba[i * 4 + 1]);
        return new FieldGrid(min, size, image.Width, image.Height, values);
    }

    /// <summary>Grid mesh with a vertex on every sample, normals from central differences, uv = world xz / 4.</summary>
    private static Mesh GroundMesh(FieldGrid grid)
    {
        var count = grid.Width * grid.Height;
        var positions = new Vector3[count];
        var normals = new Vector3[count];
        var uvs = new Vector2[count];
        var step = grid.Size / (grid.Width - 1);
        for (var j = 0; j < grid.Height; j++)
        {
            for (var i = 0; i < grid.Width; i++)
            {
                var x = grid.Min.X + i * step;
                var z = grid.Min.Y + j * step;
                var k = j * grid.Width + i;
                positions[k] = new Vector3(x, grid.At(i, j), z);
                var dx = (grid.At(i + 1, j) - grid.At(i - 1, j)) / (2f * step);
                var dz = (grid.At(i, j + 1) - grid.At(i, j - 1)) / (2f * step);
                normals[k] = Vector3.Normalize(new Vector3(-dx, 1f, -dz));
                uvs[k] = new Vector2(x, z) * 0.25f;
            }
        }
        var indices = new uint[(grid.Width - 1) * (grid.Height - 1) * 6];
        var n = 0;
        for (var j = 0; j < grid.Height - 1; j++)
        {
            for (var i = 0; i < grid.Width - 1; i++)
            {
                var a = (uint)(j * grid.Width + i);
                var b = a + 1;
                var c = a + (uint)grid.Width;
                var d = c + 1;
                // Counter-clockwise seen from above (+y).
                indices[n++] = a;
                indices[n++] = c;
                indices[n++] = b;
                indices[n++] = b;
                indices[n++] = c;
                indices[n++] = d;
            }
        }
        return Mesh.Create("field.ground", positions, normals, uvs, null, null, indices);
    }

    /// <summary>Unit UV sphere.</summary>
    private static Mesh Sphere(string name, int slices, int stacks)
    {
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        for (var s = 0; s <= stacks; s++)
        {
            var phi = MathF.PI * s / stacks;
            for (var l = 0; l <= slices; l++)
            {
                var theta = MathF.Tau * l / slices;
                var n = new Vector3(MathF.Sin(phi) * MathF.Cos(theta), MathF.Cos(phi), MathF.Sin(phi) * MathF.Sin(theta));
                positions.Add(n);
                normals.Add(n);
                uvs.Add(new Vector2(l / (float)slices, s / (float)stacks));
            }
        }
        var indices = new List<uint>();
        for (var s = 0; s < stacks; s++)
        {
            for (var l = 0; l < slices; l++)
            {
                var a = (uint)(s * (slices + 1) + l);
                var b = a + (uint)(slices + 1);
                indices.AddRange([a, a + 1, b, a + 1, b + 1, b]);
            }
        }
        return Mesh.Create(name, positions, normals, uvs, null, null, [.. indices]);
    }
}
