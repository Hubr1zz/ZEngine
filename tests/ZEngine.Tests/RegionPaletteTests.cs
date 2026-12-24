using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Palettes of regions (预研规划 第 3 节"区域调色板") without a device: text, row check, borders and weights.</summary>
public sealed class RegionPaletteTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("zengine-palettes-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>A palette of one color per row.</summary>
    internal static Palette Flat(string name, string color, string row = "wall", int index = 0) => PaletteFile.Parse($"palette.name = {name}\nrow.{row}.edge = {color}\nrow.{row}.index = {index}\nrow.{row}.ramp.dither = 0\nrow.{row}.ramp.steps = 0\nrow.{row}.secondary = 0\nrow.{row}.stop.0.color = {color}\nrow.{row}.stop.0.pos = 0\nrow.{row}.stop_count = 1\n", name);

    private static string Text(Palette palette, string color) => $"palette.name = {palette.Name}\nrow.wall.edge = {color}\nrow.wall.index = 0\nrow.wall.ramp.dither = 0\nrow.wall.ramp.steps = 0\nrow.wall.secondary = 0\nrow.wall.stop.0.color = {color}\nrow.wall.stop.0.pos = 0\nrow.wall.stop_count = 1\n";

    private static PalettePair Pair(string color)
    {
        var palette = Flat(color, color);
        return new PalettePair(palette, palette);
    }

    private static (string, Vector3, Vector3, PalettePair?, float) Region(string name, Vector3 min, Vector3 max, PalettePair? palettes, float blend = 2f) => (name, min, max, palettes, blend);

    [Fact]
    public void WithoutPalettesOfRegionsNothingIsKept()
    {
        var regions = new RegionPalettes([Region("a", Vector3.Zero, Vector3.One, null), Region("b", Vector3.One, new Vector3(2f), null)]);
        Assert.Empty(regions.Regions);
        Assert.Empty(regions.Pairs);
        Assert.Equal(default, regions.At(Vector3.Zero));
        Assert.Same(RegionPalettes.None, RegionPalettes.FromScene(TestScenes.Compose("entity.a.transform.position = 0 0 0\n"), default, _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void NeighboursMixHalfAndHalfOnTheirFaceAndNotBeyondTheSmallerBlend()
    {
        var regions = new RegionPalettes([Region("a", Vector3.Zero, new Vector3(10f), Pair("FF0000"), 4f), Region("b", new Vector3(10f, 0f, 0f), new Vector3(30f, 10f, 10f), Pair("0000FF"), 2f)]);
        var face = Assert.Single(regions.Faces);
        Assert.Equal(1f, face.HalfWidth);
        Assert.Equal((10f, 10f), (face.Min.X, face.Max.X));
        var (a, b) = (regions.At(new Vector3(9.9999f, 5f, 5f)), regions.At(new Vector3(10.0001f, 5f, 5f)));
        Assert.Equal((a.Slot, a.Other), (b.Other, b.Slot));
        Assert.Equal(0.5f, a.Weight, 3);
        Assert.Equal(0.5f, b.Weight, 3);
        // smoothstep: a quarter of the way.
        Assert.Equal(0.15625f, regions.At(new Vector3(9.5f, 5f, 5f)).Weight, 4);
        Assert.Equal(0f, regions.At(new Vector3(8.9f, 5f, 5f)).Weight);
        Assert.Equal(0f, regions.At(new Vector3(11.1f, 5f, 5f)).Weight);
        // The outer walls do not mix, and outside goes on what is inside.
        Assert.Equal(0f, regions.At(new Vector3(0f, 5f, 5f)).Weight);
        Assert.Equal(new PaletteMix(a.Slot, a.Slot, 0f), regions.At(new Vector3(-50f, 5f, 5f)));
    }

    [Fact]
    public void ZeroBlendOfOneSideCutsHard()
    {
        var regions = new RegionPalettes([Region("a", Vector3.Zero, new Vector3(10f), Pair("FF0000"), 0f), Region("b", new Vector3(10f, 0f, 0f), new Vector3(20f, 10f, 10f), null)]);
        Assert.Empty(regions.Faces);
        Assert.NotEqual(regions.At(new Vector3(9.99f, 5f, 5f)).Slot, regions.At(new Vector3(10.01f, 5f, 5f)).Slot);
    }

    [Fact]
    public void TheSmallestRegionWinsAndMixesOnItsOwnFaces()
    {
        var regions = new RegionPalettes([Region("hall", Vector3.Zero, new Vector3(20f), null), Region("booth", new Vector3(8f, 0f, 8f), new Vector3(12f, 4f, 12f), Pair("00FF00"))]);
        // The booth stands on the floor of the hall: five faces look into it, the sixth has nothing behind it.
        Assert.Equal(5, regions.Faces.Count);
        Assert.Equal(new PaletteMix(1, 1, 0f), regions.At(new Vector3(10f, 0f, 10f)));
        Assert.Equal(new PaletteMix(0, 0, 0f), regions.At(new Vector3(3f, 1f, 3f)));
        var (inside, outside) = (regions.At(new Vector3(8.0001f, 1f, 10f)), regions.At(new Vector3(7.9999f, 1f, 10f)));
        Assert.Equal((1, 0), (inside.Slot, inside.Other));
        Assert.Equal((0, 1), (outside.Slot, outside.Other));
        Assert.Equal(0.5f, inside.Weight, 3);
        Assert.Equal(0.5f, outside.Weight, 3);
    }

    [Fact]
    public void RegionsThatMeetInAnEdgeOrShareTheirPalettesHaveNoFace()
    {
        var red = Pair("FF0000");
        Assert.Empty(new RegionPalettes([Region("a", Vector3.Zero, new Vector3(10f), red), Region("b", new Vector3(10f, 10f, 0f), new Vector3(20f, 20f, 10f), null)]).Faces);
        var same = new RegionPalettes([Region("a", Vector3.Zero, new Vector3(10f), red), Region("b", new Vector3(10f, 0f, 0f), new Vector3(20f, 10f, 10f), red)]);
        Assert.Empty(same.Faces);
        Assert.Single(same.Pairs);
    }

    /// <summary>Text written in decimals leaves gaps and overlaps of a rounding error; the face must not vanish or double.</summary>
    [Theory]
    [InlineData(10.004f)]
    [InlineData(9.996f)]
    public void FacesSurviveRounding(float start)
    {
        var regions = new RegionPalettes([Region("a", Vector3.Zero, new Vector3(10f), Pair("FF0000")), Region("b", new Vector3(start, 0f, 0f), new Vector3(30f, 10f, 10f), null)]);
        Assert.Single(regions.Faces);
        Assert.InRange(regions.At(new Vector3(9.9f, 5f, 5f)).Weight, 0.3f, 0.5f);
        Assert.InRange(regions.At(new Vector3(10.1f, 5f, 5f)).Weight, 0.3f, 0.5f);
    }

    [Fact]
    public void MoreFacesThanFitLeaveOutTheFarthest()
    {
        // A chessboard of 8 x 4 rooms has 52 faces.
        var regions = new RegionPalettes(Enumerable.Range(0, 32).Select(i => Region($"r{i:00}", new Vector3(i % 8 * 10f, 0f, i / 8 * 10f), new Vector3(i % 8 * 10f + 10f, 10f, i / 8 * 10f + 10f), (i % 8 + i / 8) % 2 == 0 ? null : Pair("FF0000"))));
        Assert.Equal(52, regions.Faces.Count);
        var frame = new FrameUniforms();
        regions.Write(ref frame, new Vector3(75f, 5f, 35f));
        Assert.Equal(RegionPalettes.MaxBorders, (int)frame.PaletteBorderCount);
        var starts = new List<Vector3>();
        for (var i = 0; i < RegionPalettes.MaxBorders; i++)
            starts.Add(frame.PaletteBorders[i].Min);
        Assert.Contains(new Vector3(70f, 0f, 30f), starts);
        Assert.DoesNotContain(new Vector3(10f, 0f, 0f), starts);
    }

    [Fact]
    public void AFrameKnowsTheNearestRegionsOfALargeWorldInOrderOfSize()
    {
        var regions = new RegionPalettes(Enumerable.Range(0, 60).Select(i => Region($"r{i:00}", new Vector3(i * 10f, 0f, 0f), new Vector3(i * 10f + 10f, 10f, 10f + i % 3), i % 2 == 0 ? null : Pair("FF0000"))));
        var frame = new FrameUniforms();
        regions.Write(ref frame, new Vector3(455f, 5f, 5f));
        Assert.Equal(RegionPalettes.MaxRegions, (int)frame.PaletteRegionCount);
        Assert.InRange((int)frame.PaletteBorderCount, 1, RegionPalettes.MaxBorders);
        var starts = new List<float>();
        var volume = 0f;
        for (var i = 0; i < RegionPalettes.MaxRegions; i++)
        {
            var size = frame.PaletteRegions[i].Max - frame.PaletteRegions[i].Min;
            Assert.True(size.X * size.Y * size.Z >= volume);
            volume = size.X * size.Y * size.Z;
            starts.Add(frame.PaletteRegions[i].Min.X);
        }
        Assert.Contains(450f, starts);
        Assert.Contains(590f, starts);
        Assert.DoesNotContain(0f, starts);
        for (var i = 0; i < frame.PaletteBorderCount; i++)
        {
            var (a, b) = ((int)(frame.PaletteBorders[i].Regions & 0xFFFF), (int)(frame.PaletteBorders[i].Regions >> 16));
            Assert.Equal(10f, MathF.Abs(frame.PaletteRegions[a].Min.X - frame.PaletteRegions[b].Min.X));
        }
    }

    [Fact]
    public void RowsMustAgreeAndTheMessageNamesThem()
    {
        var wall = Flat("one", "FF0000");
        RegionPalettes.CheckRows([("one.palette", wall), ("two.palette", Flat("two", "0000FF"))]);
        var error = Assert.Throws<FormatException>(() => RegionPalettes.CheckRows([("one.palette", wall), ("two.palette", Flat("two", "0000FF", "moss", 3))]));
        Assert.Contains("row 0: 'wall' in one.palette, nothing in two.palette", error.Message, StringComparison.Ordinal);
        Assert.Contains("row 3: nothing in one.palette, 'moss' in two.palette", error.Message, StringComparison.Ordinal);
    }

    private ComposedScene Room(string palette) => TestScenes.Compose(RainWorldFolder.Region("room", Vector3.Zero, new Vector3(10f)) + palette);

    private PaletteSource Source(StringWriter log)
    {
        File.WriteAllText(Path.Combine(_folder, "world.palette"), Text(Flat("world", "808080"), "808080"));
        return new PaletteSource(new RenderSettings { PaletteOpen = "world.palette", PaletteClosed = "world.palette" }, _folder, log);
    }

    [Fact]
    public void TheSourceReadsThePalettesOfRegionsAndReloadsThem()
    {
        var log = new StringWriter();
        var source = Source(log);
        var settings = new RenderSettings { PaletteOpen = "world.palette", PaletteClosed = "world.palette" };
        var path = Path.Combine(_folder, "red.palette");
        File.WriteAllText(path, Text(Flat("red", "FF0000"), "FF0000"));
        var set = source.For(Room("entity.room.palette.open = red.palette\n"), _folder);
        var pair = Assert.Single(set.Regions.Pairs);
        Assert.Equal("red", pair.Open.Name);
        Assert.Same(pair.Open, pair.Closed);
        Assert.False(source.Poll(settings));

        File.WriteAllText(path, Text(Flat("green", "00FF00"), "00FF00") + "\n");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        Assert.True(source.Poll(settings));
        Assert.Equal("green", source.Current.Regions.Pairs[0].Open.Name);

        // Broken, or with other rows: reported, the picture stays.
        File.WriteAllText(path, "nonsense");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(10));
        Assert.False(source.Poll(settings));
        Assert.Equal("green", source.Current.Regions.Pairs[0].Open.Name);
        File.WriteAllText(path, Text(Flat("other", "0000FF"), "0000FF").Replace("wall", "moss", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(15));
        Assert.False(source.Poll(settings));
        Assert.Equal("green", source.Current.Regions.Pairs[0].Open.Name);
        Assert.Contains("must have the same rows", log.ToString(), StringComparison.Ordinal);

        // The file is right again: the next poll shows it.
        File.WriteAllText(path, Text(Flat("blue", "0000FF"), "0000FF"));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(20));
        Assert.True(source.Poll(settings));
        Assert.Equal("blue", source.Current.Regions.Pairs[0].Open.Name);
    }

    [Fact]
    public void MistakesInTheSceneAreNamed()
    {
        var source = Source(new StringWriter());
        Assert.Throws<FileNotFoundException>(() => source.For(Room("entity.room.palette.open = missing.palette\n"), _folder));
        Assert.Contains("palette.closed needs palette.open", Assert.Throws<FormatException>(() => source.For(Room("entity.room.palette.closed = world.palette\n"), _folder)).Message, StringComparison.Ordinal);
        Assert.Contains("belongs on the entity with the 'region'", Assert.Throws<FormatException>(() => source.For(Room("entity.box.transform.position = 0 0 0\nentity.box.palette.open = world.palette\n"), _folder)).Message, StringComparison.Ordinal);
        // The world's palette named by a region is the world's palette.
        Assert.Empty(source.For(Room("entity.room.palette.open = world.palette\n"), _folder).Regions.Pairs);
    }

    /// <summary>The editor shows the rest of the world, says what is wrong with which region, and takes the palette once its file is right.</summary>
    [Fact]
    public void ALenientSourceShowsTheWorldInPlaceOfPalettesItCannotUse()
    {
        File.WriteAllText(Path.Combine(_folder, "world.palette"), Text(Flat("world", "808080"), "808080"));
        var settings = new RenderSettings { PaletteOpen = "world.palette", PaletteClosed = "world.palette" };
        var source = new PaletteSource(settings, _folder, TextWriter.Null) { IsLenient = true };
        var path = Path.Combine(_folder, "red.palette");
        var room = Room("entity.room.palette.open = red.palette\n");

        var regions = source.For(room, _folder).Regions;
        Assert.Empty(regions.Pairs);
        var problem = Assert.Single(regions.Problems);
        Assert.Equal(("entity.room", "open", "red.palette"), (problem.Region, problem.Field, problem.Reference));
        Assert.Contains("not found", problem.Message, StringComparison.Ordinal);
        Assert.False(source.Poll(settings));

        File.WriteAllText(path, Text(Flat("other", "0000FF"), "0000FF").Replace("wall", "moss", StringComparison.Ordinal));
        Assert.True(source.Poll(settings));
        Assert.Equal(new PaletteRowDifference(0, "'wall'", "'moss'"), Assert.Single(Assert.Single(source.Current.Regions.Problems).Rows));

        File.WriteAllText(path, Text(Flat("red", "FF0000"), "FF0000"));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        Assert.True(source.Poll(settings));
        Assert.Empty(source.Current.Regions.Problems);
        Assert.Equal("red", Assert.Single(source.Current.Regions.Pairs).Open.Name);

        Assert.Equal("open", Assert.Single(source.For(Room("entity.room.palette.closed = red.palette\n"), _folder).Regions.Problems).Field);
        Assert.Empty(source.For(Room("entity.box.transform.position = 0 0 0\nentity.box.palette.open = red.palette\n"), _folder).Regions.Pairs);
    }

    [Fact]
    public void TheRegionsOfAPointAreThoseWhosePalettesMixThere()
    {
        var regions = new RegionPalettes([Region("hall", Vector3.Zero, new Vector3(10f), Pair("FF0000"), 4f), Region("corridor", new Vector3(10f, 0f, 0f), new Vector3(20f, 10f, 10f), Pair("0000FF"), 4f)]);
        var (region, other, weight) = regions.RegionsAt(new Vector3(10.5f, 5f, 5f));
        Assert.Equal(("corridor", "hall"), (region!.Name, other!.Name));
        Assert.Equal(regions.At(new Vector3(10.5f, 5f, 5f)).Weight, weight);
        Assert.InRange(weight, 0.1f, 0.49f);
        Assert.Null(RegionPalettes.None.RegionsAt(Vector3.Zero).Region);
    }
}

/// <summary>What the shaders make of the palettes of regions.</summary>
[Trait("Category", "Gpu")]
public sealed class RegionPaletteGpuTests
{
    private const int Width = 320;
    private const int Height = 180;

    private static readonly Vector3 _min = new(-40f, -1f, -40f);
    private static readonly Vector3 _max = new(40f, 20f, 40f);

    /// <summary>A lit floor through two regions that meet at x = 0.</summary>
    private static Scene Floor(Palette world, params (Palette Left, Palette Right)[] regions)
    {
        var scene = new Scene("regions") { PaletteOpen = world, PaletteClosed = world };
        var material = scene.DefaultMaterialIndex();
        scene.Meshes.Add(BuiltinScenes.Box("ground", new Vector3(-40f, -0.1f, -40f), new Vector3(40f, 0f, 40f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, Vector4.One, material));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(0.2f, -1f, 0.1f)), Vector3.One, 3f, 0f, 0f, 0f));
        foreach (var (left, right) in regions)
            scene.RegionPalettes = new RegionPalettes([("left", _min, _max with { X = 0f }, new PalettePair(left, left), 4f), ("right", _min with { X = 0f }, _max, new PalettePair(right, right), 4f)]);
        return scene;
    }

    private static Palette Color(string name, string color) => RegionPaletteTests.Flat(name, color);

    private static CameraPose Down(float x) => new(new Vector3(x, 6f, 0f), 0f, -MathF.PI / 2f + 0.01f);

    private static RenderSettings Settings(bool fog) => new() { BloomEnabled = false, FogEnabled = fog, FogDensity = 0.05f, TaaEnabled = false, ProbeEnabled = false, PostVignette = 0f };

    private static byte[] Draw(Scene scene, RenderSettings settings, CameraPose camera, int frames = 1)
    {
        var result = Headless.Render(scene, Width, Height, settings, camera, frames, log: TextWriter.Null);
        Assert.Equal(0, result.GpuErrors);
        return result.Pixels;
    }

    private static int Largest(byte[] a, byte[] b)
    {
        var largest = 0;
        for (var i = 0; i < a.Length; i++)
            largest = Math.Max(largest, Math.Abs(a[i] - b[i]));
        return largest;
    }

    private static Vector3 Average(byte[] pixels)
    {
        var sum = Vector3.Zero;
        for (var i = 0; i < pixels.Length; i += 4)
            sum += new Vector3(pixels[i], pixels[i + 1], pixels[i + 2]);
        return sum / (pixels.Length / 4);
    }

    [Fact]
    public void FarFromTheFaceEachSideLooksLikeAWorldWithItsPalette()
    {
        var (grey, red, blue) = (Color("grey", "808080"), Color("red", "A03020"), Color("blue", "2040A0"));
        var both = Floor(grey, (red, blue));
        foreach (var fog in new[] { false, true })
        {
            var settings = Settings(fog);
            Assert.InRange(Largest(Draw(both, settings, Down(-20f)), Draw(Floor(red), settings, Down(-20f))), 0, fog ? 2 : 0);
            Assert.InRange(Largest(Draw(both, settings, Down(20f)), Draw(Floor(blue), settings, Down(20f))), 0, fog ? 2 : 0);
        }
    }

    /// <summary>Two palettes of the same content are one palette: neither the mixing nor the fog that is colored slice by slice shows.</summary>
    [Fact]
    public void EqualPalettesLookLikeOne()
    {
        var one = Floor(Color("red", "A03020"));
        var two = Floor(Color("red", "A03020"), (Color("left", "A03020"), Color("right", "A03020")));
        var level = new CameraPose(new Vector3(-6f, 2f, 0f), -MathF.PI / 2f, -0.2f);
        Assert.InRange(Largest(Draw(one, Settings(true), level, 4), Draw(two, Settings(true), level, 4)), 0, 2);
    }

    [Fact]
    public void TheDebugViewMatchesTheCpuMirror()
    {
        var scene = Floor(Color("grey", "808080"), (Color("red", "A03020"), Color("blue", "2040A0")));
        var settings = Settings(false);
        settings.DebugView = DebugView.PaletteRegion;
        settings.Tonemap = 0;
        var left = Average(Draw(scene, settings, Down(-20f)));
        var right = Average(Draw(scene, settings, Down(20f)));
        var pixels = Draw(scene, settings, Down(0f));
        var halfWidth = 6f * MathF.Tan(MathF.PI / 6f) * Width / Height;
        for (var x = 4; x < Width; x += 8)
        {
            var i = (Height / 2 * Width + x) * 4;
            var world = ((x + 0.5f) / Width * 2f - 1f) * halfWidth;
            var mix = scene.RegionPalettes.At(new Vector3(world, 0.01f, 0f));
            var share = mix.Slot == 1 ? 1f - mix.Weight : mix.Weight;
            var expected = Vector3.Lerp(right, left, share);
            Assert.InRange(Vector3.Distance(expected, new Vector3(pixels[i], pixels[i + 1], pixels[i + 2])), 0f, 5f);
        }
    }

    /// <summary>The camera goes from one region into the other in the fog: the picture changes in small steps, without a jump at the face.</summary>
    [Fact]
    public void PassingFromRegionToRegionIsSmooth()
    {
        var scene = Floor(Color("grey", "808080"), (Color("red", "A03020"), Color("blue", "2040A0")));
        var colors = Enumerable.Range(0, 25).Select(i => Average(Draw(scene, Settings(true), new CameraPose(new Vector3(-3f + i * 0.25f, 3f, 0f), 0f, -1.2f)))).ToList();
        var whole = Vector3.Distance(colors[0], colors[^1]);
        Assert.True(whole > 15f, $"the two ends differ by {whole}");
        var steps = colors.Zip(colors.Skip(1), Vector3.Distance).ToList();
        Assert.True(steps.Max() < whole * 0.15f, string.Join(' ', steps));
    }
}
