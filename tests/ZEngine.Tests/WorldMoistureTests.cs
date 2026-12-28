using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Streaming;

namespace ZEngine.Tests;

/// <summary>The moisture field of a streamed world (docs/雨淋潮湿.md 12.3) without a device: values, tiles and the window.</summary>
public sealed class WorldMoistureTests : IDisposable
{
    private static readonly MoistureSettings _settings = new(0.2f, new Vector4(0f, 10f, 1f, 0.5f), 0.5f);

    private readonly RainWorldFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    internal static string Source(string name, Vector3 position, string shape, float radius, float delta) => FormattableString.Invariant($"""
        entity.{name}.moisture_source.delta = {delta}
        entity.{name}.moisture_source.end = 4 0 0
        entity.{name}.moisture_source.normal = 0 1 0
        entity.{name}.moisture_source.radius = {radius}
        entity.{name}.moisture_source.shape = {shape}
        entity.{name}.transform.position = {position.X} {position.Y} {position.Z}
        entity.{name}.transform.rotation = 0 0 0
        entity.{name}.transform.scale = 1 1 1

        """);

    private WorldMoisture Open(params (string Name, string Text)[] regions) => _folder.Open(null, new StringWriter(), _settings, regions).Moisture!;

    private static string Own(string region, float value) => FormattableString.Invariant($"entity.{region}.region_moisture.base = {value}\nentity.{region}.region_moisture.height = 0 10 1 1\n\n");

    /// <summary>With nothing but points and segments the value is that of the single scene's formula.</summary>
    [Fact]
    public void AWorldOfOneRegionHasTheFieldOfTheScene()
    {
        var text = RainWorldFolder.Region("yard", Vector3.Zero, new Vector3(60f)) + Source("wet", new Vector3(2f, 1f, 3f), "point", 3f, 0.6f) + Source("pipe", new Vector3(-9f, 2f, 0f), "segment", 2f, 0.4f) + Source("lamp", new Vector3(3f, 2f, 3f), "point", 1.5f, -0.8f);
        var world = Open(("yard", text));
        Assert.True(ParamFile.TryParse("moisture.base = 0.2\nmoisture.height = 0 10 1 0.5\nmoisture.bounds = -20 -2 -20 20 12 20\nmoisture.resolution = 4 4 4\n", out var file, out var error), error);
        var scene = MoistureField.Read(file, TestScenes.Compose(text))!;
        var largest = 0f;
        for (var i = 0; i < 4000; i++)
        {
            var p = new Vector3(i % 20 - 10f, i / 20 % 10 - 1f, i / 200 - 10f);
            largest = MathF.Max(largest, MathF.Abs(world.Evaluate(p) - scene.Evaluate(p)));
        }
        Assert.True(largest < 0.001f, $"differs by {largest}");
    }

    [Fact]
    public void ARegionHasItsOwnBaseAndAPlaneStaysInItsRegion()
    {
        var cellar = RainWorldFolder.Region("cellar", new Vector3(0f, -2f, 0f), new Vector3(20f, 4f, 20f)) + Own("cellar", 0.8f) + Source("floor", new Vector3(0f, -2.6f, 0f), "plane", 0.3f, 0.15f);
        var closet = RainWorldFolder.Region("closet", new Vector3(-6f, -2f, 0f), new Vector3(6f, 4f, 6f)) + Own("closet", 0f);
        var hall = RainWorldFolder.Region("hall", new Vector3(20f, -2f, 0f), new Vector3(20f, 4f, 20f));
        var world = Open(("cellar", cellar), ("closet", closet), ("hall", hall));
        Assert.Equal(0.8f, world.Evaluate(new Vector3(4f, -1.5f, 0f)), 3);
        Assert.Equal(0.5f, world.Evaluate(new Vector3(10f, -1.5f, 0f)), 3);
        Assert.Equal(0.2f, world.Evaluate(new Vector3(12f, -1.5f, 0f)), 3);
        // The smaller region wins inside the larger one, and outside all regions the world's value holds.
        Assert.Equal(0f, world.Evaluate(new Vector3(-6f, -1.5f, 0f)), 3);
        Assert.Equal(0.2f, world.Evaluate(new Vector3(100f, 0f, 0f)), 3);
        Assert.Equal(0.95f, world.Evaluate(new Vector3(6f, -2.6f, 5f)), 3);
        Assert.Equal(0.2f, world.Evaluate(new Vector3(20f, -2.6f, 0f)), 3);
    }

    /// <summary>Tiles hold the evaluated field, also those that are filled by height alone.</summary>
    [Fact]
    public void TilesHoldTheField()
    {
        var world = Open(("yard", RainWorldFolder.Region("yard", Vector3.Zero, new Vector3(100f)) + Own("yard", 0.6f) + Source("wet", new Vector3(-3f, 1f, 3f), "point", 2f, 0.3f)));
        var buffers = new WorldMoisture.Buffers();
        foreach (var tile in (ReadOnlySpan<(int X, int Y, int Z)>)[(-1, 0, 0), (1, 0, 1), (2, -1, -1), (3, 0, 0), (9, 0, 0)])
        {
            world.Fill(tile, buffers);
            for (var i = 0; i < MoistureWindow.BytesPerTile; i += 97)
            {
                var cell = new Vector3(i % 32, i / 32 % 32, i / 1024) + new Vector3(tile.X, tile.Y, tile.Z) * 32f;
                var expected = world.Evaluate((cell + new Vector3(0.5f)) * 0.5f);
                Assert.True(MathF.Abs(expected - buffers.Texels[i] / 255f) < 0.0021f, $"tile {tile}, cell {cell}: {buffers.Texels[i] / 255f}, field {expected}");
            }
        }
    }

    [Fact]
    public void OnlyARegionHasRegionMoisture()
    {
        var text = RainWorldFolder.Region("yard", Vector3.Zero, new Vector3(10f)) + RainWorldFolder.Box("ground", Vector3.Zero, Vector3.One) + Own("ground", 0.5f);
        var error = Assert.Throws<FormatException>(() => Open(("yard", text)));
        Assert.Contains("entity.ground", error.Message, StringComparison.Ordinal);
    }

    /// <summary>The box the shader reads never holds a tile that is not there: it shrinks when the window moves and grows when all have come.</summary>
    [Fact]
    public void TheBoxHoldsLoadedTilesOnly()
    {
        var window = new MoistureWindow(_settings);
        Assert.True(window.Follow(Vector3.Zero));
        Assert.Equal(window.Min, window.Max);
        LoadAll(window);
        Assert.Equal((new Vector3(-64f, -32f, -64f), new Vector3(64f, 32f, 64f)), (window.Min, window.Max));
        Assert.False(window.Follow(new Vector3(11f, 0f, 0f)));
        Assert.True(window.Follow(new Vector3(13f, 0f, 0f)));
        Assert.Equal((new Vector3(-48f, -32f, -64f), new Vector3(64f, 32f, 64f)), (window.Min, window.Max));
        Assert.True(window.IsLoaded((3, 0, 0)));
        Assert.False(window.IsLoaded((4, 0, 0)) || window.IsLoaded((-4, 0, 0)));
        LoadAll(window);
        Assert.Equal(new Vector3(80f, 32f, 64f), window.Max);
        Assert.True(window.Follow(new Vector3(1000f, 0f, 0f)));
        Assert.True(window.Max.X <= window.Min.X);
        Assert.Equal((224, 96, 32), window.Texel((-1, -1, 9)));
    }

    /// <summary>Around a world that is smaller than the window the window stands still, along every axis where the world fits with a tile to spare; along the others it follows the camera.</summary>
    [Fact]
    public void AWindowLargerThanTheWorldStaysAroundIt()
    {
        // Tiles of 16 m, 8 x 4 x 8 of them. The world: 30 m wide around x = 25, 20 m high around y = 10, and 200 m long.
        var window = new MoistureWindow(_settings) { Content = (new Vector3(10f, 0f, -100f), new Vector3(40f, 20f, 100f)) };
        Assert.True(window.Follow(new Vector3(500f, 300f, 0f)));
        Assert.Equal((-2, -1, -4), window.First);
        Assert.False(window.Follow(new Vector3(-500f, -300f, 11f)));
        Assert.True(window.Follow(new Vector3(0f, 0f, 13f)));
        Assert.Equal((-2, -1, -3), window.First);
    }

    private static void LoadAll(MoistureWindow window)
    {
        for (var i = 0; i < MoistureWindow.Tiles; i++)
            window.MarkLoaded((window.First.X + i % 8, window.First.Y + i / 8 % 4, window.First.Z + i / 32));
    }
}

/// <summary>The moisture field of a streamed world in the picture.</summary>
[Trait("Category", "Gpu")]
[Collection(GpuCollection.Name)]
public sealed class WorldMoistureGpuTests : IDisposable
{
    private const int Width = 320;
    private const int Height = 180;

    private readonly RainWorldFolder _folder = new();
    private readonly LoadQueue _queue = new();

    public void Dispose()
    {
        _queue.Dispose();
        _folder.Dispose();
    }

    /// <summary>The same place as a scene and as a world: the debug view and the material mask agree, away from the origin and where the window has wrapped around.</summary>
    [Theory]
    [InlineData(-104f)]
    [InlineData(200f)]
    public void AWorldIsAsDampAsAScene(float x)
    {
        var center = new Vector3(x, 0f, 0f);
        var text = RainWorldFolder.Region("yard", center, new Vector3(80f)) + RainWorldFolder.Box("ground", center - new Vector3(0f, 0.1f, 0f), new Vector3(28f, 0.2f, 28f)) + RainWorldFolder.Box("wall", center + new Vector3(0f, 2f, -6f), new Vector3(20f, 4f, 0.4f)) + WorldMoistureTests.Source("wet", center + new Vector3(-3f, 0f, -5f), "point", 3f, 0.7f) + "entity.sun.light.type = directional\nentity.sun.light.intensity = 3\nentity.sun.transform.position = 0 10 0\nentity.sun.transform.rotation = -60 30 0\nentity.sun.transform.scale = 1 1 1\n\n";
        var keys = FormattableString.Invariant($"moisture.base = 0.2\nmoisture.height = 0 10 1 0.5\nmoisture.bounds = {x - 16f} -8 -16 {x + 16f} 8 16\nmoisture.resolution = 64 32 64\n") + "weathering.rows = moss rust dust grime\nweathering.moss = 0.55 0.85 0.66 0.42 0.9\nweathering.streak = 0.8 0.4 0.09 2.2\nweathering.dust = 0.5 0.25 1.8\nweathering.grime = 0.5 0.1 1.2 0.6\nweathering.material.floor = 0.6 0.2 0.9 0\n";
        Assert.True(ParamFile.TryParse(keys, out var file, out var error), error);
        var palette = PaletteFile.Load(Path.Combine(TestRepo.Root, "testbed/assets/palettes/a2_shaft.open.palette"));
        var camera = new CameraPose(center + new Vector3(0f, 3f, 8f), 0f, -0.3f);
        foreach (var view in (ReadOnlySpan<DebugView>)[DebugView.Moisture, DebugView.None])
        {
            var alone = SceneLoader.Load(TestScenes.Compose(text), TestRepo.Root, TextWriter.Null);
            var world = Present(MoistureSettings.Read(file)!, text, palette);
            var plain = Present(MoistureSettings.Read(file)!, text, palette);
            alone.PaletteOpen = alone.PaletteClosed = palette;
            Assert.True(MoistureData.ApplyIfPresent(alone, file, TextWriter.Null));
            Assert.True(Weathering.ApplyIfPresent(alone, file, palette, TextWriter.Null));
            Assert.True(Weathering.ApplyIfPresent(world, file, palette, TextWriter.Null));
            var expected = Draw(alone);
            var different = Different(expected, Draw(world));
            Assert.True(different < Width * Height / 200, $"{view}: {different} pixels differ");
            if (view == DebugView.None)
                Assert.True(Different(expected, Draw(plain)) > Width * Height / 20, "the material mask shows nothing");

            byte[] Draw(Scene scene) => Headless.Render(scene, Width, Height, new RenderSettings { DebugView = view, ProbeEnabled = false }, camera, log: TextWriter.Null).Pixels;
        }
    }

    private Scene Present(MoistureSettings settings, string text, Palette palette)
    {
        var scene = new WorldPresentation(_folder.Open(null, new StringWriter(), settings, ("yard", text)), palette, _queue, true, TextWriter.Null, allowGaps: true).Scene;
        scene.PaletteOpen = scene.PaletteClosed = palette;
        return scene;
    }

    private static int Different(byte[] a, byte[] b)
    {
        var count = 0;
        for (var i = 0; i < a.Length; i += 4)
        {
            if (Math.Abs(a[i] - b[i]) > 8 || Math.Abs(a[i + 1] - b[i + 1]) > 8 || Math.Abs(a[i + 2] - b[i + 2]) > 8)
                count++;
        }
        return count;
    }
}
