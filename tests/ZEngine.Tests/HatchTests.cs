using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Pen strokes: the hatch.* parameters, the ink of a palette row and the switch of a material.</summary>
public sealed class HatchTests
{
    [Fact]
    public void ParametersParseAndClamp()
    {
        var settings = new RenderSettings();
        settings.Apply(Params("hatch.strength = 3\nhatch.patch = 0.5\nhatch.crease = nan\nhatch.fade_near = 30\nhatch.fade_far = 5\nhatch.lines_min = 9\nhatch.lines_max = 2\nhatch.scatter = 90\nhatch.grain = 0.2\ndebug.view = hatch\n"), new StringWriter());
        Assert.Equal(1f, settings.Hatch.Strength);
        Assert.Equal(0.5f, settings.Hatch.Patch);
        Assert.Equal(0.6f, settings.Hatch.Crease);
        Assert.True(settings.Hatch.FadeFar > settings.Hatch.FadeNear);
        Assert.Equal((9f, 9f, 25f, 0.2f), (settings.Hatch.LinesMin, settings.Hatch.LinesMax, settings.Hatch.Scatter, settings.Hatch.Grain));
        Assert.Equal(DebugView.Hatch, settings.DebugView);
        // A bound that moves alone takes the other one along.
        settings.Apply(Params("hatch.fade_near = 50\n"), new StringWriter());
        Assert.True(settings.Hatch.FadeFar > 50f);
    }

    [Fact]
    public void InkIsOptionalAndDarkerThanTheFirstStopWithoutOne()
    {
        var dark = new Vector3(0.2f, 0.25f, 0.3f);
        var row = new PaletteRow("wall", 0, false, [new PaletteStop(0f, dark), new PaletteStop(1f, Vector3.One)], Vector3.One, 0, 0f);
        var plain = PaletteFile.Write(new Palette("test", [row]));
        Assert.DoesNotContain("ink", plain);
        var first = row.SampleOkLab(0f);
        Assert.Equal(first with { X = first.X * PaletteRow.DefaultInkLightness }, row.InkOkLab());

        var text = PaletteFile.Write(new Palette("test", [row with { Ink = new Vector3(1f, 0f, 0f) }]));
        Assert.Contains("row.wall.ink = FF0000\n", text);
        var read = PaletteFile.Parse(text, "test");
        Assert.Equal(text, PaletteFile.Write(read));
        Assert.Equal(new Vector3(1f, 0f, 0f), read.Rows[0].Ink);
        Assert.NotEqual(read.Rows[0].Ink, PaletteFile.Derive(read, "closed", -0.08f, -0.015f).Rows[0].Ink);
        Assert.Contains("row.wall.ink", Assert.Throws<FormatException>(() => PaletteFile.Parse(text.Replace("ink = FF0000", "ink = red"), "test")).Message);
    }

    [Fact]
    public void MaterialSwitchIsOffUnlessWritten()
    {
        var entry = new MaterialEntry("Wall", "grey", MaterialEntry.NoRow, 0f, 0f, 0f, false, Vector3.One, Vector3.One);
        var plain = MaterialsFile.Write([entry]);
        Assert.DoesNotContain("hatch", plain);
        Assert.False(MaterialsFile.Parse(plain, "test")[0].Hatch);

        var text = MaterialsFile.Write([entry with { Hatch = true }]);
        var read = MaterialsFile.Parse(text, "test");
        Assert.True(read[0].Hatch);
        Assert.Equal(text, MaterialsFile.Write(read));
        Assert.Contains("hatch", Assert.Throws<FormatException>(() => MaterialsFile.Parse(text.Replace("hatch = 1", "hatch = 2"), "test")).Message);

        var scene = new Scene("test");
        scene.Materials.Add(new Material("Wall", 0, 0f, Vector3.One, false));
        MaterialsFile.Apply(scene, read, Palette.Default, "test");
        Assert.True(scene.Materials[0].Hatch);
        // --import-materials keeps the switch.
        Assert.True(MaterialsFile.Import(scene, Params(text), Palette.Default, new StringWriter())[0].Hatch);
    }

    [Fact]
    public void LinesFollowVUnlessTheMaterialSaysU()
    {
        var entry = new MaterialEntry("Trim", "grey", MaterialEntry.NoRow, 0f, 0f, 0f, false, Vector3.One, Vector3.One) { Hatch = true };
        var plain = MaterialsFile.Write([entry]);
        Assert.DoesNotContain("hatch_along", plain);
        Assert.False(MaterialsFile.Parse(plain, "test")[0].HatchAlongU);

        var text = MaterialsFile.Write([entry with { HatchAlongU = true }]);
        Assert.Contains("material.Trim.hatch_along = u\n", text);
        var read = MaterialsFile.Parse(text, "test");
        Assert.True(read[0].HatchAlongU);
        Assert.Equal(text, MaterialsFile.Write(read));
        Assert.Contains("hatch_along", Assert.Throws<FormatException>(() => MaterialsFile.Parse(text.Replace("hatch_along = u", "hatch_along = w"), "test")).Message);

        var scene = new Scene("test");
        scene.Materials.Add(new Material("Trim", 0, 0f, Vector3.One, false));
        MaterialsFile.Apply(scene, read, Palette.Default, "test");
        Assert.True(scene.Materials[0].HatchAlongU);
        Assert.True(MaterialsFile.Import(scene, Params(text), Palette.Default, new StringWriter())[0].HatchAlongU);
    }

    private static ParamFile Params(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        return file;
    }
}

/// <summary>Pen strokes through the real pipeline (needs a GPU adapter).</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class HatchGpuTests
{
    private const int Size = 384;

    /// <summary>A wall in the dark gets strokes only with the switch on its material; hatch.strength = 0 and the distance take them away.</summary>
    [Fact]
    public void OnlySwitchedMaterialsNearTheCameraGetStrokes()
    {
        var plain = Render(Wall(false, null), Settings());
        Assert.InRange(Changed(plain, Render(Wall(true, null), Settings())), 0.02f, 0.6f);
        Assert.Equal(plain, Render(Wall(true, null), Settings(0f)));
        var far = Settings();
        far.Hatch.FadeNear = 0.1f;
        far.Hatch.FadeFar = 1f;
        Assert.Equal(plain, Render(Wall(true, null), far));
    }

    /// <summary>The lines turn with the surface: on a wall turned by 90 degrees they run across, more of them side by side than above each other.</summary>
    [Fact]
    public void LinesFollowTheSurface()
    {
        var settings = Settings();
        settings.DebugView = DebugView.Hatch;
        settings.Hatch.Cross = 0.99f;
        settings.Hatch.Patch = 0f;
        var upright = Steps(Render(Wall(true, null), settings));
        var turned = Wall(true, null);
        turned.Instances[0] = new MeshInstance(0, Matrix4x4.CreateRotationZ(MathF.PI / 2f), Vector4.One, 0);
        var lying = Steps(Render(turned, settings));
        Assert.True(upright.X > 1.5f * upright.Y, $"{upright}");
        Assert.True(lying.Y > 1.5f * lying.X, $"{lying}");
        // hatch_along = u turns them on the surface itself.
        var along = Wall(true, null);
        along.Materials[0] = along.Materials[0] with { HatchAlongU = true };
        var across = Steps(Render(along, settings));
        Assert.True(across.Y > 1.5f * across.X, $"{across}");
    }

    /// <summary>Where the light falls off across the wall, a short group is drawn as a whole or not at all.</summary>
    [Fact]
    public void LightNeverCutsShortGroups()
    {
        var (drawn, left, cut) = CountLines();
        Assert.True(drawn > 10 && left > 5 && cut <= (drawn + left) / 50, $"drawn {drawn}, left out {left}, cut {cut}");
    }

    /// <summary>Long lines end where the light begins; with hatch.light_cut = 0 groups with a dark middle reach into it.</summary>
    [Fact]
    public void LightCutsLongGroups()
    {
        Assert.Equal(0, InTheLamp(1f));
        Assert.True(InTheLamp(0f) > 20);
    }

    // Pixels in a line within the circle the lamp keeps free of them.
    private static int InTheLamp(float lightCut)
    {
        var settings = Settings();
        settings.DebugView = DebugView.Hatch;
        settings.Hatch.CrossShare = settings.Hatch.Patch = settings.Hatch.Grain = 0f;
        settings.Hatch.LongShare = 1f;
        settings.Hatch.LightCut = lightCut;
        var pixels = Render(LampWall(), settings);
        return Enumerable.Range(0, Size * Size).Count(i => pixels[i * 4] > 100 && Vector2.Distance(new Vector2(i % Size, i / Size), new Vector2(54f, 146f)) < 130f);
    }

    private static Scene LampWall()
    {
        var scene = Wall(true, null);
        scene.Lights.Add(new Light(LightType.Point, new Vector3(-1.2f, 0.4f, 1f), -Vector3.UnitZ, Vector3.One, 2.5f, 6f, 0f, 0f));
        return scene;
    }

    private static (int Drawn, int Left, int Cut) CountLines()
    {
        var settings = Settings();
        settings.DebugView = DebugView.Hatch;
        settings.Hatch.CrossShare = 0f;
        settings.Hatch.LongShare = 0f;
        settings.Hatch.Strength = 1f;
        var scene = LampWall();
        settings.Hatch.Patch = 0f;
        settings.Hatch.Grain = 1f;
        var all = Render(scene, settings);
        settings.Hatch.Grain = 0f;
        var some = Render(scene, settings);

        var seen = new bool[Size * Size];
        var (drawn, left, cut) = (0, 0, 0);
        for (var start = 0; start < seen.Length; start++)
        {
            if (seen[start] || all[start * 4] < 200)
                continue;
            // One line: the connected full pixels.
            var line = new List<int> { start };
            seen[start] = true;
            for (var i = 0; i < line.Count; i++)
            {
                foreach (var next in new[] { line[i] - 1, line[i] + 1, line[i] - Size, line[i] + Size })
                {
                    if (next < 0 || next >= seen.Length || seen[next] || all[next * 4] < 200)
                        continue;
                    seen[next] = true;
                    line.Add(next);
                }
            }
            if (line.Count < 12)
                continue;
            var shares = line.Select(i => some[i * 4] / (float)all[i * 4]).ToList();
            if (shares.Max() - shares.Min() > 0.35f)
                cut++;
            else if (shares.Average() > 0.5f)
                drawn++;
            else
                left++;
        }
        return (drawn, left, cut);
    }

    /// <summary>A wall seen from the side gets no lines, and far away they are fainter.</summary>
    [Fact]
    public void SideOnAndFarWallsGetFewerLines()
    {
        var settings = Settings();
        settings.DebugView = DebugView.Hatch;
        settings.Hatch.FadeNear = 1f;
        settings.Hatch.FadeFar = 12f;
        var near = Render(Wall(true, null), settings).Where((_, i) => i % 4 == 0).Max();
        var away = Wall(true, null);
        away.Camera = new CameraPose(new Vector3(0f, 0f, 6f), 0f, 0f);
        Assert.InRange(Render(away, settings).Where((_, i) => i % 4 == 0).Max(), 0.1f * near, 0.9f * near);

        var (side, plain) = (Wall(true, null), Wall(false, null));
        side.Instances[0] = plain.Instances[0] = new MeshInstance(0, Matrix4x4.CreateRotationY(float.DegreesToRadians(45f)), Vector4.One, 0);
        Assert.NotEqual(Render(plain, settings), Render(side, settings));
        settings.Hatch.GrazeStart = 5f;
        settings.Hatch.GrazeEnd = 10f;
        Assert.Equal(Render(plain, settings), Render(side, settings));
    }

    /// <summary>hatch.crease: on a wall in full light lines gather under a ledge and nowhere else.</summary>
    [Fact]
    public void LinesGatherUnderALedge()
    {
        var settings = Settings();
        settings.DebugView = DebugView.Hatch;
        settings.Hatch.Patch = 0f;
        settings.Hatch.Reach = 0.5f;
        var scene = Wall(true, null, 50f);
        scene.Materials.Add(new Material("Ledge", 0, 0f, Vector3.One, false));
        scene.Meshes.Add(BuiltinScenes.Box("ledge", new Vector3(-5f, 0.5f, 0f), new Vector3(5f, 0.6f, 0.4f)));
        scene.Instances.Add(new MeshInstance(1, Matrix4x4.Identity, Vector4.One, 1));
        Assert.Equal(0, Lines(Render(scene, settings), 0f, 1f));
        settings.Hatch.Crease = 1f;
        var pixels = Render(scene, settings);
        var (under, below) = (Lines(pixels, 0.35f, 0.5f), Lines(pixels, 0.7f, 1f));
        Assert.True(under > 200 && below < under / 20, $"under {under}, below {below}");
    }

    /// <summary>hatch.form: of two walls equally dark the one turned away from the light has more lines.</summary>
    [Fact]
    public void SidesAwayFromTheLightGetMoreLines()
    {
        var settings = Settings();
        settings.DebugView = DebugView.Hatch;
        settings.Hatch.Form = 1f;
        var scene = Wall(true, null);
        var toward = Lines(Render(scene, settings), 0f, 1f);
        scene.Lights[0] = new Light(LightType.Directional, Vector3.Zero, Vector3.UnitZ, Vector3.One, 0.02f, 0f, 0f, 0f);
        var away = Lines(Render(scene, settings), 0f, 1f);
        Assert.True(away > 2000 && toward < away / 3, $"toward {toward}, away {away}");
    }

    /// <summary>hatch.pale_lines and hatch.pale_ink: in the same shade a pale wall has fewer and fainter lines than a dark one.</summary>
    [Fact]
    public void PaleSurfacesGetFewerAndFainterLines()
    {
        var settings = Settings();
        settings.DebugView = DebugView.Hatch;
        settings.Hatch.Patch = 0f;
        int Count(float grey, float lines, float ink)
        {
            var scene = Wall(true, null);
            scene.PaletteOpen = scene.PaletteClosed = new Palette("test", [new PaletteRow("wall", 0, false, [new PaletteStop(0f, new Vector3(grey)), new PaletteStop(1f, new Vector3(grey))], new Vector3(grey), 0, 0f)]);
            (settings.Hatch.PaleLines, settings.Hatch.PaleInk) = (lines, ink);
            return Lines(Render(scene, settings), 0f, 1f);
        }
        var (dark, pale) = (Count(0.2f, 0.6f, 0f), Count(0.9f, 0.6f, 0f));
        Assert.True(pale > 0 && pale < 0.7f * dark, $"dark {dark}, pale {pale}");
        Assert.Equal(dark, Count(0.9f, 0f, 0f));
        Assert.Equal(dark, Count(0.2f, 1f, 1f));
        Assert.Equal(0, Count(0.9f, 0f, 0.95f));   // still there, but fainter than what counts as a line
    }

    /// <summary>Crossing lines only come where it is darkest, and hatch.cross_width and hatch.cross_length make them finer and shorter.</summary>
    [Fact]
    public void CrossingLinesAreShortFineAndOnlyInTheDark()
    {
        var settings = Settings();
        settings.DebugView = DebugView.Hatch;
        settings.Hatch.Patch = 0f;
        settings.Hatch.Cross = 0.8f;
        settings.Hatch.CrossShare = 1f;
        settings.Hatch.ToneDark = 0f;   // the grain alone sets the density
        settings.Hatch.ToneLight = 0.01f;
        // Brightness the crossing layer adds to the picture.
        long Added(float density, float width)
        {
            settings.Hatch.Grain = density;
            settings.Hatch.CrossWidth = width;
            settings.Hatch.Cross = 0.99f;
            settings.Hatch.CrossShare = 0f;
            var without = Render(Wall(true, null, 50f), settings).Sum(value => (long)value);
            settings.Hatch.Cross = 0.8f;
            settings.Hatch.CrossShare = 1f;
            return Render(Wall(true, null, 50f), settings).Sum(value => (long)value) - without;
        }
        var (wide, fine) = (Added(1f, 1f), Added(1f, 0.5f));
        // Below the darkness only the edges of lines change that lie under a crossing line left out.
        var half = Added(0.6f, 1f);
        Assert.True(half < wide / 20 && fine > 0 && fine < 0.8f * wide, $"half dark {half}, wide {wide}, fine {fine}");
    }

    /// <summary>hatch.break_width: a near line finer than that breaks up into dashes that are no wider or darker; far away it stays whole.</summary>
    [Fact]
    public void FineLinesBreakUpNearTheCamera()
    {
        var settings = Settings();
        settings.DebugView = DebugView.Hatch;
        settings.Hatch.Patch = settings.Hatch.CrossShare = 0f;
        byte[] Draw(float width, float breakWidth)
        {
            (settings.Hatch.WidthPx, settings.Hatch.BreakWidth) = (width, breakWidth);
            return Render(Wall(true, null), settings);
        }
        var (whole, broken) = (Draw(0.5f, 0f), Draw(0.5f, 1f));
        var (lines, dashes) = (Lines(whole, 0f, 1f), Lines(broken, 0f, 1f));
        Assert.True(lines > 1000 && dashes > 0.2f * lines && dashes < 0.8f * lines, $"lines {lines}, dashes {dashes}");
        Assert.All(whole.Zip(broken), pair => Assert.True(pair.Second <= pair.First));
        Assert.Equal(Draw(1f, 0f), Draw(1f, 1f));
        (settings.Hatch.FadeNear, settings.Hatch.FadeFar, settings.Hatch.FadeCurve, settings.Hatch.FarWidth) = (0.1f, 5f, 1f, 1f);   // the wall is 3 m away: the limit has shrunk below the width
        Assert.Equal(Draw(0.5f, 0f), Draw(0.5f, 1f));
    }

    // Pixels in a line between two heights of the picture (0 = top) in the debug view.
    private static int Lines(byte[] pixels, float top, float bottom)
    {
        var count = 0;
        for (var i = (int)(top * Size) * Size; i < (int)(bottom * Size) * Size; i++)
        {
            if (pixels[i * 4] > 100)
                count++;
        }
        return count;
    }

    /// <summary>hatch.grain gives a wall in full light a few strokes.</summary>
    [Fact]
    public void GrainDrawsSomeStrokesInTheLight()
    {
        var settings = Settings();
        settings.Hatch.Grain = 0.6f;
        settings.Hatch.Patch = 0f;
        Assert.InRange(Changed(Render(Wall(false, null, 50f), settings), Render(Wall(true, null, 50f), settings)), 0.002f, 0.3f);
    }

    /// <summary>Light takes strokes away: a wall in full light has none.</summary>
    [Fact]
    public void LitWallStaysBlank()
    {
        Assert.Equal(Render(Wall(false, null, 50f), Settings()), Render(Wall(true, null, 50f), Settings()));
    }

    /// <summary>The lines have the ink of the row, and the debug view shows nothing on other materials.</summary>
    [Fact]
    public void LinesHaveTheInkOfTheRow()
    {
        var pixels = Render(Wall(true, new Vector3(1f, 0f, 0f)), Settings());
        var red = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] > pixels[i + 1] + 60)
                red++;
        }
        Assert.InRange(red / (float)(Size * Size), 0.01f, 0.6f);

        var view = Settings();
        view.DebugView = DebugView.Hatch;
        Assert.Contains(Render(Wall(true, null), view).Where((_, i) => i % 4 == 0), value => value > 100);
        Assert.All(Render(Wall(false, null), view).Where((_, i) => i % 4 == 0), value => Assert.Equal(0, value));
    }

    private static RenderSettings Settings(float strength = 0.85f)
    {
        var settings = new RenderSettings { BloomEnabled = false, TaaEnabled = false, FogEnabled = false };
        settings.Hatch.Strength = strength;
        settings.Hatch.Crease = settings.Hatch.Form = settings.Hatch.Stain = settings.Hatch.PaleLines = settings.Hatch.PaleInk = 0f;   // one flat wall turned to the light
        return settings;
    }

    private static byte[] Render(Scene scene, RenderSettings settings)
    {
        var result = Headless.Render(scene, Size, Size, settings);
        Assert.Equal(0, result.GpuErrors);
        return result.Pixels;
    }

    // Sum of the brightness steps between neighbors in x and in y.
    private static Vector2 Steps(byte[] pixels)
    {
        var steps = Vector2.Zero;
        for (var y = 0; y < Size - 1; y++)
        {
            for (var x = 0; x < Size - 1; x++)
            {
                var here = pixels[(y * Size + x) * 4];
                steps += new Vector2(Math.Abs(here - pixels[(y * Size + x + 1) * 4]), Math.Abs(here - pixels[((y + 1) * Size + x) * 4]));
            }
        }
        return steps;
    }

    private static float Changed(byte[] a, byte[] b)
    {
        var count = 0;
        for (var i = 0; i < a.Length; i += 4)
        {
            if (Math.Abs(a[i] - b[i]) > 3)
                count++;
        }
        return count / (a.Length / 4f);
    }

    // A wall 3 m in front of the camera, its palette row grey from dark to light.
    private static Scene Wall(bool hatch, Vector3? ink, float light = 0.02f)
    {
        var scene = new Scene("hatch");
        var row = new PaletteRow("wall", 0, false, [new PaletteStop(0f, new Vector3(0.35f)), new PaletteStop(1f, new Vector3(0.9f))], new Vector3(0.6f), 0, 0f) { Ink = ink };
        scene.PaletteOpen = scene.PaletteClosed = new Palette("test", [row]);
        scene.Materials.Add(new Material("Wall", 0, 0f, Vector3.One, false) { Hatch = hatch });
        scene.Meshes.Add(BuiltinScenes.Box("wall", new Vector3(-5f, -5f, -0.2f), new Vector3(5f, 5f, 0f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, Vector4.One, 0));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, -Vector3.UnitZ, Vector3.One, light, 0f, 0f, 0f));
        scene.Camera = new CameraPose(new Vector3(0f, 0f, 3f), 0f, 0f);
        return scene;
    }
}
