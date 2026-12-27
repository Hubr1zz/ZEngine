using System.Buffers.Binary;
using System.Text;
using ZEngine.Tools.Assets;

namespace ZEngine.Tests;

/// <summary>The asset check behind <c>ZTestbed assets check</c> (<c>docs/素材规范.md</c>), on small files the tests write.</summary>
public sealed class AssetCheckTests : IDisposable
{
    private const string SpecText = """
        texel.min = 192
        texel.max = 1280
        texture.side_max = 2048
        texture.side_multiple = 4
        texture.folders = textures
        triangles.max = 5000
        lod.levels = 700:2 3000:3
        level.files = whole.glb
        origin.margin = 0.05
        audio.sample_rate = 48000
        audio.bits = 16
        audio.channels_placed = 1
        audio.channels_ambient = 2
        audio.loop_seconds_placed = 6
        audio.loop_seconds_ambient = 12
        skip.folders = thumbs
        """;

    private static readonly AssetSpec _spec = AssetSpec.Parse(SpecText, "test");

    private readonly string _folder = Directory.CreateTempSubdirectory("zengine-assets-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    /// <summary>A node with a flat square around its own origin: <paramref name="Cells"/> by <paramref name="Cells"/> quads, <paramref name="Size"/> meters wide, moved <paramref name="X"/> meters.</summary>
    private sealed record Part(string Node, int Cells = 1, int Size = 2, int X = 0);

    [Fact]
    public void AModelIsMeasuredFromItsVertexData()
    {
        var model = ModelFacts.Read(Write("rooms/slab.glb", Glb(1024, "stone", false, new Part("slab", 2, 2, 3))));
        var part = Assert.Single(model.Parts);
        Assert.Equal(8, part.Triangles);
        Assert.Equal(-1, part.Level);
        Assert.Equal(2f, part.Min.X, 4);
        Assert.Equal(4f, part.Max.X, 4);
        Assert.Equal(1f, part.Max.Z, 4);
        Assert.Equal(new ModelImage("color", 1024, 1024), Assert.Single(model.Images));
        var surface = Assert.Single(model.Surfaces);
        Assert.Equal("stone", surface.Material);
        Assert.Equal(512f, surface.PixelsPerMeter!.Value, 1);
    }

    [Fact]
    public void AModelWithinTheSpecHasNoFindings()
    {
        Write("rooms/slab.glb", Glb(1024, "stone", false, new Part("slab")));
        var report = Check();
        Assert.Empty(report.Findings);
        Assert.Equal(1, report.Files);
    }

    [Fact]
    public void TexelDensityOutsideTheRangeIsFound()
    {
        Write("rooms/thin.glb", Glb(1024, "stone", false, new Part("thin", 1, 20)));
        Write("rooms/dense.glb", Glb(2048, "stone", false, new Part("dense", 1, 1)));
        // All of the surface on one point of the texture: a palette ramp, which has no density.
        Write("rooms/ramp.glb", Glb(64, "stone", true, new Part("ramp", 1, 20)));
        Assert.Equal([("rooms/dense.glb", AssetCheck.TexelRule), ("rooms/thin.glb", AssetCheck.TexelRule)], Rules());
    }

    [Fact]
    public void ATextureInAFileNextToTheModelCountsForItsDensity()
    {
        // tools/externalize-textures.ps1 moves the images out of the models; the model then names the file.
        Write("rooms/textures/stone_wall.png", Png(1024, 1024));
        Write("rooms/textures/big.png", Png(8192, 8192));
        Write("rooms/thin.glb", Glb(1024, "textures/stone_wall.png", "stone", false, new Part("thin", 1, 20)));
        Write("rooms/fine.glb", Glb(1024, "textures/stone_wall.png", "stone", false, new Part("fine")));
        // The size of such an image is a finding of its own file, not of every model that uses it; a missing one has no density.
        Write("rooms/large.glb", Glb(8192, "textures/big.png", "stone", false, new Part("large", 1, 8)));
        Write("rooms/lost.glb", Glb(1024, "textures/gone.png", "stone", false, new Part("lost", 1, 20)));
        Assert.Equal([("rooms/textures/big.png", AssetCheck.TextureRule), ("rooms/thin.glb", AssetCheck.TexelRule)], Rules());
    }

    [Fact]
    public void AnOriginOutsideTheModelIsFound()
    {
        Write("rooms/far.glb", Glb(1024, "stone", false, new Part("far", 1, 2, 5)));
        var finding = Assert.Single(Check().Findings);
        Assert.Equal(AssetCheck.OriginRule, finding.Rule);
        Assert.Contains("x 4..6", finding.Message);
    }

    [Fact]
    public void MoreTrianglesNeedMoreLevelsOfDetail()
    {
        Write("decor/heavy.glb", Glb(0, "stone", false, new Part("heavy", 20)));
        Write("decor/light.glb", Glb(0, "stone", false, new Part("light", 18)));
        Write("decor/levels.glb", Glb(0, "stone", false, new Part("levels_LOD0", 20), new Part("levels_LOD1", 10)));
        Write("decor/same.glb", Glb(0, "stone", false, new Part("same_LOD0", 20), new Part("same_LOD1", 20)));
        // 3200 triangles need three levels; a whole level in one file needs none and has no limit.
        Write("decor/two.glb", Glb(0, "stone", false, new Part("two_LOD0", 40), new Part("two_LOD1", 10)));
        Write("decor/three.glb", Glb(0, "stone", false, new Part("three_LOD0", 40), new Part("three_LOD1", 10), new Part("three_LOD2", 4)));
        Write("decor/whole.glb", Glb(0, "stone", false, new Part("whole", 51)));
        var report = Check();
        Assert.Equal([("decor/heavy.glb", AssetCheck.LodRule), ("decor/same.glb", AssetCheck.LodRule), ("decor/two.glb", AssetCheck.LodRule)], Rules(report));
        Assert.Contains("needs 3", report.Findings[2].Message);
    }

    [Fact]
    public void TooManyTrianglesAreFoundAtTheFinestLevelOnly()
    {
        Write("rooms/huge.glb", Glb(0, "stone", false, new Part("huge_LOD0", 51), new Part("huge_LOD1", 20), new Part("huge_LOD2", 4)));
        var finding = Assert.Single(Check().Findings);
        Assert.Equal(AssetCheck.TrianglesRule, finding.Rule);
        Assert.Contains("5202", finding.Message);
    }

    [Fact]
    public void NamesMustBeLowerSnakeCase()
    {
        Write("rooms/Slab-A.glb", Glb(1024, "StoneWall", false, new Part("slab")));
        // A whole level in one file keeps its material names.
        Write("rooms/whole.glb", Glb(1024, "StoneWall", false, new Part("whole")));
        Assert.Equal([("rooms/Slab-A.glb", AssetCheck.MaterialRule), ("rooms/Slab-A.glb", AssetCheck.NameRule)], Rules());
    }

    [Fact]
    public void TextureSizesAreCheckedInModelsAndInTextureFolders()
    {
        Write("rooms/big.glb", Glb(4096, "stone", false, new Part("big", 1, 8)));
        Write("textures/odd.png", Png(130, 64));
        Write("textures/fine.png", Png(128, 64));
        // Not a texture folder (a height map has its own size), and a folder the spec skips.
        Write("meadow/height.png", Png(129, 129));
        Write("thumbs/textures/odd.png", Png(130, 64));
        var report = Check();
        Assert.Equal([("rooms/big.glb", AssetCheck.TextureRule), ("textures/odd.png", AssetCheck.TextureRule)], Rules(report));
        Assert.Equal(3, report.Files);
    }

    [Fact]
    public void SoundsAreCheckedForFormatAndForTheirSoundFiles()
    {
        Write("sounds/amb_room.flac", Flac(48000, 2, 16, 12));
        Write("sounds/amb_room.sound", "file = amb_room.flac\nattenuation = none\nloop = 1\n");
        Write("sounds/step.flac", Flac(48000, 1, 16, 1));
        Write("sounds/step.sound", "file = step.flac\nattenuation = inverse\n");
        Write("sounds/wide.flac", Flac(48000, 2, 16, 1));
        Write("sounds/wide.sound", "file = wide.flac\nattenuation = linear\n");
        Write("sounds/beep.sound", "file = gen:sine 440\n");
        Write("sounds/low.flac", Flac(44100, 2, 24, 10));
        Write("sounds/low.sound", "file = low.flac\n");
        Write("sounds/alone.flac", Flac(48000, 2, 16, 2));
        Write("sounds/gone.sound", "file = gone.flac\n");
        // Ten seconds are enough for a loop at a place, not for one that is everywhere.
        Write("sounds/hum.flac", Flac(48000, 1, 16, 10));
        Write("sounds/hum.sound", "file = hum.flac\nattenuation = inverse\nloop = 1\n");
        Write("sounds/short.flac", Flac(48000, 2, 16, 10));
        Write("sounds/short.sound", "file = short.flac\nloop = 1\n");
        Write("sounds/raw.wav", "RIFF");
        Write("sounds/broken.flac", "nothing");
        Assert.Equal(
            [
                ("sounds/alone.flac", AssetCheck.AudioOrphanRule), ("sounds/broken.flac", AssetCheck.UnreadableRule), ("sounds/gone.sound", AssetCheck.AudioMissingRule),
                ("sounds/low.flac", AssetCheck.AudioFormatRule), ("sounds/raw.wav", AssetCheck.AudioFormatRule), ("sounds/short.sound", AssetCheck.AudioLoopRule),
                ("sounds/wide.sound", AssetCheck.AudioChannelsRule),
            ],
            Rules());
    }

    [Fact]
    public void ABaselineHidesKnownFindingsAndNamesFixedOnes()
    {
        Write("rooms/far.glb", Glb(1024, "stone", false, new Part("far", 1, 2, 5)));
        Write("rooms/Slab-A.glb", Glb(1024, "StoneWall", false, new Part("slab")));
        var findings = Check().Findings;
        var all = AssetBaseline.Parse(AssetBaseline.Write(findings), "test");
        Assert.Equal(3, all.Count);
        Assert.Empty(all.New(findings));
        Assert.Empty(all.Gone(findings));
        // The message is not compared: the model may change as long as it breaks the same rule.
        var one = AssetBaseline.Parse($"# known\n\nrooms/far.glb: {AssetCheck.OriginRule}: was elsewhere\nrooms/gone.glb: {AssetCheck.LodRule}: fixed since\n", "test");
        Assert.Equal([("rooms/Slab-A.glb", AssetCheck.MaterialRule), ("rooms/Slab-A.glb", AssetCheck.NameRule)], [.. one.New(findings).Select(finding => (finding.Path, finding.Rule))]);
        Assert.Equal([$"rooms/gone.glb: {AssetCheck.LodRule} (1)"], one.Gone(findings));
        Assert.Contains("line 2", Assert.Throws<FormatException>(() => AssetBaseline.Parse("# known\nnot a finding\n", "test")).Message);
    }

    [Fact]
    public void ASingleFileCanBeChecked()
    {
        var path = Write("rooms/far.glb", Glb(1024, "stone", false, new Part("far", 1, 2, 5)));
        Write("rooms/other.glb", Glb(1024, "stone", false, new Part("other", 1, 2, 5)));
        Assert.Equal([("rooms/far.glb", AssetCheck.OriginRule)], Rules(AssetCheck.Run(_folder, [path], _spec)));
    }

    [Fact]
    public void TheSpecNeedsEveryKeyAndKnowsNoOther()
    {
        Assert.Equal([(700, 2), (3000, 3)], _spec.LodLevels);
        Assert.Equal(["whole.glb"], _spec.LevelFiles);
        Assert.Contains("'lod.levels' is not a list", Assert.Throws<FormatException>(() => AssetSpec.Parse(SpecText.Replace("700:2", "700"), "test")).Message);
        Assert.Contains("missing key 'skip.folders'", Assert.Throws<FormatException>(() => AssetSpec.Parse(SpecText.Replace("skip.folders = thumbs", ""), "test")).Message);
        Assert.Contains("unknown key 'texel.mean'", Assert.Throws<FormatException>(() => AssetSpec.Parse(SpecText + "\ntexel.mean = 1", "test")).Message);
        Assert.Contains("'triangles.max' is not a whole number", Assert.Throws<FormatException>(() => AssetSpec.Parse(SpecText.Replace("5000", "many"), "test")).Message);
    }

    [Fact]
    public void TheSpecOfTheRepositoryReadsEveryCheckedInAsset()
    {
        var spec = AssetSpec.Load(Path.Combine(TestRepo.Root, AssetSpec.DefaultPath));
        var games = Directory.EnumerateDirectories(Path.Combine(TestRepo.Root, "games")).Select(game => Path.Combine(game, "assets")).Where(Directory.Exists);
        // The shared folder (the decor library) is not in every copy of the engine, so the count only says that the folders were found.
        string[] shared = [Path.Combine(TestRepo.Root, "testbed", "assets"), Path.Combine(TestRepo.Root, "assets")];
        var report = AssetCheck.Run(TestRepo.Root, [.. games, .. shared.Where(Directory.Exists)], spec);
        Assert.True(report.Files > 10, $"{report.Files} files");
        Assert.Empty(report.Findings.Where(finding => finding.Rule == AssetCheck.UnreadableRule).Select(finding => $"{finding.Path}: {finding.Message}"));
    }

    private AssetReport Check() => AssetCheck.Run(_folder, [_folder], _spec);

    private (string Path, string Rule)[] Rules() => Rules(Check());

    private static (string Path, string Rule)[] Rules(AssetReport report) => [.. report.Findings.Select(finding => (finding.Path, finding.Rule))];

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string Write(string name, string text) => Write(name, Encoding.UTF8.GetBytes(text));

    /// <summary>The first bytes of a PNG: enough for its size.</summary>
    private static byte[] Png(int width, int height)
    {
        var bytes = new byte[32];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(bytes, 0);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
        return bytes;
    }

    /// <summary>The head of a FLAC file: the marker and the block that states the format.</summary>
    private static byte[] Flac(int sampleRate, int channels, int bits, int seconds)
    {
        var bytes = new byte[42];
        "fLaC"u8.CopyTo(bytes);
        bytes[4] = 0x80;
        bytes[7] = 34;
        var packed = ((ulong)sampleRate << 44) | ((ulong)(channels - 1) << 41) | ((ulong)(bits - 1) << 36) | (ulong)((long)sampleRate * seconds);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(18), packed);
        return bytes;
    }

    /// <summary>
    /// A binary glTF file of flat squares that all use one material. <paramref name="texture"/> is the side of its color
    /// image, 0 for none; <paramref name="flat"/> puts every vertex on one point of the image.
    /// </summary>
    private static byte[] Glb(int texture, string material, bool flat, params Part[] parts) => Glb(texture, null, material, flat, parts);

    /// <summary>The same with the color image in the file <paramref name="imageFile"/> next to the model instead of inside it (null: inside).</summary>
    private static byte[] Glb(int texture, string? imageFile, string material, bool flat, params Part[] parts)
    {
        var bin = new MemoryStream();
        var views = new List<string>();
        var accessors = new List<string>();
        var meshes = new List<string>();
        var nodes = new List<string>();

        int View(byte[] data)
        {
            views.Add($$"""{"buffer":0,"byteOffset":{{bin.Length}},"byteLength":{{data.Length}}}""");
            bin.Write(data);
            bin.Write(new byte[(4 - data.Length % 4) % 4]);
            return views.Count - 1;
        }

        byte[] Floats(IEnumerable<float> values) => [.. values.SelectMany(BitConverter.GetBytes)];

        foreach (var part in parts)
        {
            var side = part.Cells + 1;
            var grid = Enumerable.Range(0, side * side).Select(i => (X: i % side / (float)part.Cells, Z: i / side / (float)part.Cells)).ToArray();
            var cells = Enumerable.Range(0, part.Cells * part.Cells).Select(i => i / part.Cells * side + i % part.Cells);
            var first = accessors.Count;
            accessors.Add($$"""{"bufferView":{{View(Floats(grid.SelectMany(p => new[] { (p.X - 0.5f) * part.Size, 0f, (p.Z - 0.5f) * part.Size })))}},"componentType":5126,"count":{{grid.Length}},"type":"VEC3"}""");
            accessors.Add($$"""{"bufferView":{{View(Floats(grid.SelectMany(p => flat ? new[] { 0.5f, 0.5f } : new[] { p.X, p.Z })))}},"componentType":5126,"count":{{grid.Length}},"type":"VEC2"}""");
            accessors.Add($$"""{"bufferView":{{View([.. cells.SelectMany(a => new[] { a, a + side, a + 1, a + 1, a + side, a + side + 1 }).SelectMany(BitConverter.GetBytes)])}},"componentType":5125,"count":{{part.Cells * part.Cells * 6}},"type":"SCALAR"}""");
            meshes.Add($$"""{"primitives":[{"attributes":{"POSITION":{{first}},"TEXCOORD_0":{{first + 1}}},"indices":{{first + 2}},"material":0}]}""");
            nodes.Add($$"""{"name":"{{part.Node}}","mesh":{{meshes.Count - 1}},"translation":[{{part.X}},0,0]}""");
        }
        var images = "";
        var color = "";
        if (texture > 0)
        {
            var source = imageFile == null ? $"\"mimeType\":\"image/png\",\"bufferView\":{View(Png(texture, texture))}" : $"\"uri\":\"{imageFile}\"";
            images = $$""","images":[{"name":"color",{{source}}}],"textures":[{"source":0}]""";
            color = ""","pbrMetallicRoughness":{"baseColorTexture":{"index":0}}""";
        }
        var json = $$"""{"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[{{string.Join(",", Enumerable.Range(0, nodes.Count))}}]}],"nodes":[{{string.Join(",", nodes)}}],"meshes":[{{string.Join(",", meshes)}}],"materials":[{"name":"{{material}}"{{color}}}],"accessors":[{{string.Join(",", accessors)}}],"bufferViews":[{{string.Join(",", views)}}],"buffers":[{"byteLength":{{bin.Length}}}]{{images}}}""";
        var text = Encoding.UTF8.GetBytes(json.PadRight((json.Length + 3) / 4 * 4));
        var file = new MemoryStream();
        using var writer = new BinaryWriter(file);
        writer.Write(0x46546C67u);
        writer.Write(2u);
        writer.Write((uint)(12 + 8 + text.Length + 8 + bin.Length));
        writer.Write((uint)text.Length);
        writer.Write(0x4E4F534Au);
        writer.Write(text);
        writer.Write((uint)bin.Length);
        writer.Write(0x004E4942u);
        writer.Write(bin.ToArray());
        writer.Flush();
        return file.ToArray();
    }
}
