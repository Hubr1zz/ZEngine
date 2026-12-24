using System.Numerics;

namespace ZEngine.Render;

public static class BuiltinScenes
{
    /// <summary>Scene name of <see cref="Triangle"/> (no probes).</summary>
    public const string TriangleName = "triangle";

    /// <summary>Names accepted by <see cref="TryCreate"/>.</summary>
    public static readonly string[] Names = [TriangleName, "shadowbox", "paletteplane", "fogplane", StressName];

    /// <summary>Scene name of <see cref="Stress"/> (GPU-driven mesh draw benchmark).</summary>
    public const string StressName = "stress";

    /// <summary>The color of every stop and the edge of the <see cref="PalettePlane"/> palette row (sRGB 336699).</summary>
    public const string PalettePlaneHex = "336699";

    /// <summary>Both stops of the <see cref="FogPlane"/> palette row "fog" (sRGB 808080).</summary>
    public const string FogPlaneFogHex = "808080";

    /// <summary>Palette row index of the atmosphere row "fog" (s1-fog-volumetric-spec).</summary>
    public const int FogRowIndex = 6;

    public static bool TryCreate(string name, out Scene scene)
    {
        switch (name)
        {
            case "triangle":
                scene = Triangle();
                return true;
            case "shadowbox":
                scene = ShadowBox();
                return true;
            case "paletteplane":
                scene = PalettePlane();
                return true;
            case "fogplane":
                scene = FogPlane();
                return true;
            case StressName:
                scene = Stress();
                return true;
            default:
                scene = null!;
                return false;
        }
    }

    /// <summary>One RGB triangle (a 3-vertex mesh) at z = 0 facing +Z, camera at (0, 0, 2.2) looking down -Z.</summary>
    public static Scene Triangle()
    {
        var scene = new Scene(TriangleName);
        Vector3[] positions = [new(-0.8f, -0.6f, 0f), new(0.8f, -0.6f, 0f), new(0f, 0.8f, 0f)];
        Vector3[] normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];
        Vector4[] colors = [new(1f, 0.1f, 0.1f, 1f), new(0.1f, 1f, 0.1f, 1f), new(0.1f, 0.1f, 1f, 1f)];
        scene.Meshes.Add(Mesh.Create("triangle", positions, normals, null, null, colors, [0, 1, 2]));
        var material = scene.DefaultMaterialIndex();
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, Vector4.One, material));
        scene.Camera = new CameraPose(new Vector3(0f, 0f, 2.2f), 0f, 0f);
        return scene;
    }

    /// <summary>
    /// Shadow check: 20 m ground plane at y = 0, a 1 m box floating at y = 1..2 above the origin, one directional light
    /// pointing straight down. The camera at (0, 3, 6) looks at the origin, so the ground under the box is visible.
    /// </summary>
    public static Scene ShadowBox()
    {
        var scene = new Scene("shadowbox");
        var material = scene.DefaultMaterialIndex();
        scene.Meshes.Add(Box("ground", new Vector3(-10f, -0.1f, -10f), new Vector3(10f, 0f, 10f)));
        scene.Meshes.Add(Box("box", new Vector3(-0.5f, 1f, -0.5f), new Vector3(0.5f, 2f, 0.5f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(0.8f, 0.8f, 0.8f, 1f), material));
        scene.Instances.Add(new MeshInstance(1, Matrix4x4.Identity, new Vector4(0.8f, 0.3f, 0.2f, 1f), material));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, -Vector3.UnitY, Vector3.One, 3f, 0f, 0f, 0f));
        var position = new Vector3(0f, 3f, 6f);
        var (yaw, pitch) = Core.MathUtil.YawPitchFromForward(-position);
        scene.Camera = new CameraPose(position, yaw, pitch);
        return scene;
    }

    /// <summary>
    /// Palette check: a 10 m plane seen from above, lit straight down, with its own palette whose only row has three
    /// stops and the edge all <see cref="PalettePlaneHex"/> and a soft ramp, so every lit pixel shows exactly that color.
    /// <paramref name="t"/>, <paramref name="albedo"/> (linear baseColorFactor) and <paramref name="average"/> (linear
    /// avg_color) set up the D21 texture detail term.
    /// </summary>
    public static Scene PalettePlane(float t = 0f, Vector3? albedo = null, Vector3? average = null)
    {
        var scene = new Scene("paletteplane");
        var color = albedo ?? new Vector3(0.5f);
        scene.Materials.Add(new Material("plane", 0, 0f, average ?? color, false) { T = t });
        scene.Meshes.Add(Box("plane", new Vector3(-5f, -0.1f, -5f), new Vector3(5f, 0f, 5f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(color, 1f), 0));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, -Vector3.UnitY, Vector3.One, 3f, 0f, 0f, 0f));
        Core.OkLab.TryParseHex(PalettePlaneHex, out var srgb);
        var row = new PaletteRow("test", 0, false, [new PaletteStop(0f, srgb), new PaletteStop(0.5f, srgb), new PaletteStop(1f, srgb)], srgb, 0, 0f);
        scene.PaletteOpen = new Palette("paletteplane", [row]);
        scene.PaletteClosed = scene.PaletteOpen;
        var position = new Vector3(0f, 3f, 1f);
        var (yaw, pitch) = Core.MathUtil.YawPitchFromForward(-position);
        scene.Camera = new CameraPose(position, yaw, pitch);
        return scene;
    }

    /// <summary>
    /// Fog shader test: a wall 50 m in front of the camera with the <see cref="PalettePlaneHex"/> row (so the lit color is
    /// exactly that) and a palette row "fog" whose stops are both <see cref="FogPlaneFogHex"/>. With fog.enabled = 1, a
    /// dense distance fog and fog.max = 0.5 the center pixel is the OKLab midpoint of the two colors.
    /// </summary>
    public static Scene FogPlane()
    {
        var scene = new Scene("fogplane");
        var color = new Vector3(0.5f);
        scene.Materials.Add(new Material("wall", 0, 0f, color, false));
        scene.Meshes.Add(Box("wall", new Vector3(-100f, -100f, -60f), new Vector3(100f, 100f, -50f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(color, 1f), 0));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, -Vector3.UnitZ, Vector3.One, 3f, 0f, 0f, 0f));
        Core.OkLab.TryParseHex(PalettePlaneHex, out var wall);
        Core.OkLab.TryParseHex(FogPlaneFogHex, out var fog);
        var wallRow = new PaletteRow("test", 0, false, [new PaletteStop(0f, wall), new PaletteStop(1f, wall)], wall, 0, 0f);
        var fogRow = new PaletteRow("fog", FogRowIndex, false, [new PaletteStop(0f, fog), new PaletteStop(1f, fog)], fog, 0, 0f);
        scene.PaletteOpen = new Palette("fogplane", [wallRow, fogRow]);
        scene.PaletteClosed = scene.PaletteOpen;
        scene.Camera = new CameraPose(new Vector3(0f, 0f, 0f), 0f, 0f);
        return scene;
    }

    /// <summary>
    /// Mesh draw benchmark: a 120 m ground with 20,000 boxes on a 141 x 142 grid (0.8 m apart), 40 slightly different box
    /// meshes, 4 materials on 4 palette rows of its own palette, heights 0.3 .. 4.3 m in a pattern so the tall ones hide
    /// short ones behind them. An oblique sun casts the shadows; the camera looks down at the field from one corner.
    /// </summary>
    public static Scene Stress()
    {
        var scene = new Scene(StressName);
        string[] names = ["stone", "brick", "moss", "metal"];
        string[] hexes = ["8a8a80", "a0583c", "5c7a3c", "5a6878"];
        var rows = new List<PaletteRow>();
        for (var i = 0; i < names.Length; i++)
        {
            Core.OkLab.TryParseHex(hexes[i], out var color);
            var dark = color * 0.55f;
            rows.Add(new PaletteRow(names[i], i, false, [new PaletteStop(0f, dark), new PaletteStop(1f, color)], color, 0, 0f));
            scene.Materials.Add(new Material(names[i], (uint)i, 0f, new Vector3(0.5f), false));
        }
        scene.PaletteOpen = new Palette(StressName, rows);
        scene.PaletteClosed = scene.PaletteOpen;
        scene.Meshes.Add(Box("ground", new Vector3(-60f, -0.2f, -60f), new Vector3(60f, 0f, 60f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(0.8f, 0.8f, 0.8f, 1f), 0));
        for (var m = 0; m < 40; m++)
        {
            var half = 0.22f + m % 5 * 0.025f;
            var depth = 0.22f + m / 5 * 0.012f;
            scene.Meshes.Add(Box($"block{m}", new Vector3(-half, 0f, -depth), new Vector3(half, 1f, depth)));
        }
        const int count = 20000;
        const int perRow = 141;
        const float spacing = 0.8f;
        var origin = -(perRow - 1) * spacing * 0.5f;
        for (var i = 0; i < count; i++)
        {
            var x = i % perRow;
            var z = i / perRow;
            var height = 0.3f + (x * 7 + z * 13) % 9 * 0.5f;
            var world = Matrix4x4.CreateScale(1f, height, 1f) * Matrix4x4.CreateRotationY((x * 3 + z * 5) % 8 * 0.2f) * Matrix4x4.CreateTranslation(origin + x * spacing, 0f, origin + z * spacing);
            var tint = 0.75f + (x + z) % 5 * 0.06f;
            scene.Instances.Add(new MeshInstance(1 + (x * 11 + z * 3) % 40, world, new Vector4(tint, tint, tint, 1f), (x / 7 + z / 7) % names.Length));
        }
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(0.5f, -0.8f, 0.35f)), Vector3.One, 3f, 0f, 0f, 0f));
        var position = new Vector3(-62f, 28f, 62f);
        var (yaw, pitch) = Core.MathUtil.YawPitchFromForward(new Vector3(-10f, 0f, 10f) - position);
        scene.Camera = new CameraPose(position, yaw, pitch);
        return scene;
    }

    /// <summary>Gives each built-in material named like a row of <paramref name="palette"/> that row (others keep theirs).</summary>
    public static void ResolveRows(Scene scene, Palette palette)
    {
        for (var i = 0; i < scene.Materials.Count; i++)
        {
            var row = palette.FindRow(scene.Materials[i].Name);
            if (row != null)
                scene.Materials[i] = scene.Materials[i] with { PaletteRow = (uint)row.Index };
        }
    }

    /// <summary>Axis-aligned box with per-face normals and 0..1 uvs (24 vertices).</summary>
    public static Mesh Box(string name, Vector3 min, Vector3 max)
    {
        var positions = new List<Vector3>(24);
        var normals = new List<Vector3>(24);
        var uvs = new List<Vector2>(24);
        var indices = new List<uint>(36);
        Vector3[] faceNormals = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
        var center = (min + max) * 0.5f;
        var half = (max - min) * 0.5f;
        foreach (var n in faceNormals)
        {
            // u, v span the face so that cross(u, v) = n (counter-clockwise seen from outside).
            var u = new Vector3(n.Y + n.Z, 0f, -n.X);
            var v = Vector3.Cross(n, u);
            var start = (uint)positions.Count;
            foreach (var (su, sv) in (ReadOnlySpan<(float, float)>)[(-1f, -1f), (1f, -1f), (1f, 1f), (-1f, 1f)])
            {
                positions.Add(center + (n + u * su + v * sv) * half);
                normals.Add(n);
                uvs.Add(new Vector2((su + 1f) * 0.5f, (1f - sv) * 0.5f));
            }
            indices.AddRange([start, start + 1, start + 2, start, start + 2, start + 3]);
        }
        return Mesh.Create(name, positions, normals, uvs, null, null, indices.ToArray());
    }
}
