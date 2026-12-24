using ZCompare;

namespace ZEngine.Tests;

/// <summary>Merge gate picture comparison: manifest parsing, per-pixel diff, weakened-test and @tuned (D19) changes, fingerprint.</summary>
public class ZCompareTests
{
    private const string Manifest = """
        tolerance.channel = 2
        tolerance.pixels = 0.001
        scene.b.scene = triangle
        scene.b.params = testbed/assets/testbed.params
        scene.b.camera = default
        scene.b.size = 640x360
        scene.b.frames = 1
        scene.b.seed = 1
        scene.b.content = none
        scene.a.scene = testbed/assets/a2_shaft.glb
        scene.a.params = testbed/assets/a2_shaft.params
        scene.a.camera = 1,2,3,90,-10
        scene.a.size = 1280x720
        scene.a.frames = 4
        scene.a.seed = 7
        scene.a.content = testbed/assets/palettes testbed/assets/a2_shaft.materials
        scene.a.tolerance.pixels = 0.01
        """;

    private static SceneManifest Parse(string text)
    {
        Assert.True(SceneManifest.TryParse(text, out var manifest, out var error), error);
        return manifest;
    }

    [Fact]
    public void ManifestParsesScenesSortedWithTolerances()
    {
        var manifest = Parse(Manifest);
        Assert.Equal(["a", "b"], manifest.Scenes.Select(scene => scene.Name));
        var a = manifest.Scenes[0];
        Assert.Equal((1280, 720, 4, 7ul), (a.Width, a.Height, a.Frames, a.Seed));
        Assert.Equal(["testbed/assets/a2_shaft.glb", "testbed/assets/a2_shaft.params", "testbed/assets/palettes", "testbed/assets/a2_shaft.materials"], a.ContentPaths);
        Assert.Equal(new Tolerance(2, 0.01), manifest.ToleranceFor(a));
        Assert.Equal(new Tolerance(2, 0.001), manifest.ToleranceFor(manifest.Scenes[1]));
        Assert.Empty(manifest.Scenes[1].Content);
    }

    [Fact]
    public void TestbedArgumentsCarryEveryManifestField()
    {
        var manifest = Parse(Manifest);
        Assert.Equal(["--headless", "--out", "o", "--scene", "testbed/assets/a2_shaft.glb", "--params", "testbed/assets/a2_shaft.params", "--size", "1280x720", "--frames", "4", "--seed", "7", "--cam", "1,2,3,90,-10"], manifest.Scenes[0].TestbedArguments("o"));
        Assert.DoesNotContain("--cam", manifest.Scenes[1].TestbedArguments("o"));
        var named = Parse(Manifest.Replace("scene.b.camera = default", "scene.b.camera = Camera.001"));
        Assert.Equal(["--camera", "Camera.001"], named.Scenes[1].TestbedArguments("o").TakeLast(2));
    }

    [Theory]
    [InlineData("scene.b.seed = 1", "", "scene.b.seed is missing")]
    [InlineData("scene.b.size = 640x360", "scene.b.size = 640", "WIDTHxHEIGHT")]
    [InlineData("scene.b.frames = 1", "scene.b.frames = 0", "positive integer")]
    [InlineData("tolerance.channel = 2", "tolerance.channel = 300", "0..255")]
    [InlineData("tolerance.pixels = 0.001", "tolerance.pixels = 2", "0..1")]
    [InlineData("tolerance.pixels = 0.001", "", "are required")]
    [InlineData("scene.b.camera = default", "scene.b.camera = 1,2,3", "px,py,pz,yawDeg,pitchDeg")]
    [InlineData("scene.b.seed = 1", "scene.b.seed = 1\nscene.b.fames = 2", "unknown key 'scene.b.fames'")]
    [InlineData("scene.b.seed = 1", "scene.b.seed = 1\nscene.B2.scene = x", "lower-case")]
    [InlineData("scene.b.seed = 1", "scene.b.seed = 1\ntolerance.chanel = 2", "unknown key 'tolerance.chanel'")]
    public void ManifestRejectsIncompleteOrMistypedEntries(string oldLine, string newLine, string expected)
    {
        Assert.False(SceneManifest.TryParse(Manifest.Replace(oldLine, newLine), out _, out var error));
        Assert.Contains(expected, error);
    }

    private static Picture Flat(int width, int height, byte value)
    {
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, value);
        return new Picture(width, height, pixels);
    }

    [Fact]
    public void IdenticalPicturesHaveZeroScore()
    {
        var result = ImageDiff.Compare(Flat(8, 4, 100), Flat(8, 4, 100), 0, out var diff);
        Assert.Equal((0L, 32L, 0, 0d), (result.DifferingPixels, result.TotalPixels, result.MaxDelta, result.Fraction));
        Assert.True(result.Within(new Tolerance(0, 0)));
        Assert.NotNull(diff);
    }

    [Fact]
    public void DiffCountsPixelsBeyondChannelToleranceAndBoxesThem()
    {
        var current = Flat(8, 4, 100);
        current.Rgba[(1 * 8 + 2) * 4 + 1] = 103;   // (2,1) green +3
        current.Rgba[(3 * 8 + 5) * 4 + 2] = 60;    // (5,3) blue -40
        current.Rgba[0] = 101;                      // (0,0) red +1, within tolerance 2
        var result = ImageDiff.Compare(Flat(8, 4, 100), current, 2, out var diff);
        Assert.Equal(2, result.DifferingPixels);
        Assert.Equal(40, result.MaxDelta);
        Assert.Equal(44d / 32, result.MeanDelta, 9);
        Assert.Equal((2, 1, 4, 3), (result.BoxX, result.BoxY, result.BoxWidth, result.BoxHeight));
        Assert.Equal(2d / 32, result.Fraction, 9);
        Assert.False(result.Within(new Tolerance(2, 0.05)));
        Assert.True(result.Within(new Tolerance(2, 0.07)));
        var marked = (3 * 8 + 5) * 4;
        Assert.True(diff!.Rgba[marked] > diff.Rgba[marked + 1]);
        Assert.Equal(diff.Rgba[4], diff.Rgba[5]);
    }

    [Fact]
    public void DifferentSizesNeverPass()
    {
        var result = ImageDiff.Compare(Flat(8, 4, 100), Flat(4, 8, 100), 255, out var diff);
        Assert.False(result.SameSize);
        Assert.Null(diff);
        Assert.Equal(1, result.Fraction);
        Assert.False(result.Within(new Tolerance(255, 1)));
    }

    [Fact]
    public void PictureRoundTripsThroughPngWithTheSameHash()
    {
        var picture = Flat(5, 3, 0);
        for (var i = 0; i < picture.Rgba.Length; i++)
            picture.Rgba[i] = (byte)(i * 37);
        var path = Path.Combine(Path.GetTempPath(), $"zcompare-{Guid.NewGuid():N}.png");
        try
        {
            ImageDiff.Save(picture, path);
            var loaded = Picture.Load(path);
            Assert.Equal(picture.Rgba, loaded.Rgba);
            Assert.Equal(picture.PixelHash(), loaded.PixelHash());
            Assert.NotEqual(picture.PixelHash(), Flat(5, 3, 0).PixelHash());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void UnchangedManifestNeedsNoReview()
    {
        Assert.Empty(TextReview.ManifestChanges(Parse(Manifest), Parse(Manifest)));
    }

    [Fact]
    public void RaisedToleranceRemovedSceneAndChangedDefinitionAreReviewItems()
    {
        var current = Manifest.Replace("tolerance.channel = 2", "tolerance.channel = 8").Replace("scene.a.frames = 4", "scene.a.frames = 1").Replace("scene.a.tolerance.pixels = 0.01", "scene.a.tolerance.pixels = 0.5");
        current = string.Join('\n', current.Split('\n').Where(line => !line.StartsWith("scene.b.")));
        var items = TextReview.ManifestChanges(Parse(Manifest), Parse(current));
        Assert.Equal(4, items.Count);
        Assert.Contains(items, item => item.Kind == ReviewItem.ToleranceRaised && item.Subject == "全部场景" && item.Detail.Contains("2 → 8"));
        Assert.Contains(items, item => item.Kind == ReviewItem.ToleranceRaised && item.Subject == "a" && item.Detail.Contains("0.01 → 0.5"));
        Assert.Contains(items, item => item.Kind == ReviewItem.SceneChanged && item.Subject == "a" && item.Detail.Contains("frames：4 → 1"));
        Assert.Contains(items, item => item.Kind == ReviewItem.SceneRemoved && item.Subject == "b");
    }

    [Fact]
    public void LoweredToleranceAndAddedSceneAreNotManifestChanges()
    {
        var current = Manifest.Replace("tolerance.pixels = 0.001", "tolerance.pixels = 0").Replace("scene.a.tolerance.pixels = 0.01", "scene.a.tolerance.pixels = 0.001") + "\n" + Manifest.Split('\n').Where(line => line.StartsWith("scene.b.")).Select(line => line.Replace("scene.b.", "scene.c.")).Aggregate((x, y) => x + "\n" + y);
        Assert.Empty(TextReview.ManifestChanges(Parse(Manifest), Parse(current)));
    }

    [Fact]
    public void StricterToleranceTakesTheSmallerOfEachPart()
    {
        Assert.Equal(new Tolerance(2, 0.001), Tolerance.Stricter(new Tolerance(2, 0.5), new Tolerance(9, 0.001)));
    }

    [Fact]
    public void TunedChangesReportValueDeletedLineAndRemovedMark()
    {
        const string trunk = "fog.density = 0.02 @tuned\nlight.exposure = 0.01 @tuned   # sun\nbloom.mips = 6 @tuned\ncamera.speed = 4\ntaa.feedback = 0.9 @tuned\n";
        const string branch = "fog.density = 0.05 @tuned\nlight.exposure = 0.01\ncamera.speed = 9\ntaa.feedback = 0.9 @tuned   # unchanged\n";
        var items = TextReview.TunedChanges("a.params", trunk, branch);
        Assert.Equal(3, items.Count);
        Assert.All(items, item => Assert.Equal(ReviewItem.TunedChanged, item.Kind));
        Assert.Contains(items, item => item.Subject.EndsWith("fog.density") && item.Detail == "值 0.02 → 0.05");
        Assert.Contains(items, item => item.Subject.EndsWith("light.exposure") && item.Detail == "@tuned 标记被去掉");
        Assert.Contains(items, item => item.Subject.EndsWith("bloom.mips") && item.Detail.StartsWith("行被删除"));
    }

    [Fact]
    public void TunedChangesCoverDeletedAndBrokenFilesAndIgnoreUnmarkedOnes()
    {
        const string trunk = "a = 1 @tuned\nb = 2\n";
        Assert.Contains("文件被删除", Assert.Single(TextReview.TunedChanges("a.params", trunk, null)).Detail);
        Assert.Contains("无法解析", Assert.Single(TextReview.TunedChanges("a.params", trunk, "a 1\n")).Detail);
        Assert.Empty(TextReview.TunedChanges("a.params", "a = 1\nb = 2\n", "a = 5\n"));
        Assert.Empty(TextReview.TunedChanges("a.params", trunk, "b = 3\na = 1 @tuned\nc = 0 @tuned\n"));
    }

    [Fact]
    public void FingerprintIgnoresOrderAndScoreButNotTheBranchPicture()
    {
        var text = new ReviewItem(ReviewItem.TunedChanged, "a.params　x", "值 1 → 2");
        var picture = new ReviewItem(ReviewItem.PictureDiffers, "a", "差异像素 3%", "hash-1");
        var sameAfterTrunkMoved = picture with { Detail = "差异像素 5%" };
        Assert.Equal(ReviewItem.Fingerprint([text, picture]), ReviewItem.Fingerprint([sameAfterTrunkMoved, text]));
        Assert.NotEqual(ReviewItem.Fingerprint([text, picture]), ReviewItem.Fingerprint([text, picture with { Token = "hash-2" }]));
        Assert.NotEqual(ReviewItem.Fingerprint([text, picture]), ReviewItem.Fingerprint([picture]));
    }

    [Fact]
    public void AnApprovalHoldsWithinTheToleranceOfThePictureThatWasSeen()
    {
        var folder = Directory.CreateTempSubdirectory("zcompare-review").FullName;
        try
        {
            var store = new ReviewStore(folder);
            var text = new ReviewItem(ReviewItem.TunedChanged, "a.params　x", "值 1 → 2");
            var (seen, seenFile) = Shot("seen", 0);
            var approved = ReviewItem.Fingerprint([text, seen]);
            store.Save(approved, [text, seen], seenFile);

            // 5 of 10000 pixels are the tolerance.
            var (near, nearFile) = Shot("near", 5);
            var (far, farFile) = Shot("far", 6);
            Assert.NotEqual(approved, ReviewItem.Fingerprint([text, near]));
            Assert.True(store.Check(approved, [near, text], nearFile).Holds);
            Assert.False(store.Check(approved, [text, far], farFile).Holds);

            // The measure stays the page that was seen, not a later run within tolerance.
            store.Save(ReviewItem.Fingerprint([text, near]), [text, near], nearFile);
            Assert.False(store.Check(approved, [text, far], farFile).Holds);

            // Text word for word, nothing more, nothing less; a raised tolerance does not help.
            Assert.False(store.Check(approved, [text with { Token = "值 1 → 3" }, near], nearFile).Holds);
            Assert.False(store.Check(approved, [text, near, new ReviewItem(ReviewItem.SceneRemoved, "b", "gone")], nearFile).Holds);
            Assert.False(store.Check(approved, [near], nearFile).Holds);
            Assert.False(store.Check(approved, [text, far with { Tolerance = new Tolerance(255, 1) }], farFile).Holds);
            Assert.False(store.Check("0000000000000000", [text, near], nearFile).Holds);
            Assert.False(store.Check("../../elsewhere", [text, near], nearFile).Holds);

            // A picture swapped in the store is noticed.
            File.Copy(farFile["a"], Path.Combine(folder, "_reviews", approved, "a.png"), true);
            Assert.False(store.Check(approved, [text, near], nearFile).Holds);
        }
        finally
        {
            Directory.Delete(folder, true);
        }

        (ReviewItem Item, Dictionary<string, string> Files) Shot(string name, int changedPixels)
        {
            var rgba = Enumerable.Repeat((byte)100, 100 * 100 * 4).ToArray();
            for (var i = 0; i < changedPixels; i++)
                rgba[i * 4] = 200;
            var picture = new Picture(100, 100, rgba);
            var file = Path.Combine(folder, name + ".png");
            ImageDiff.Save(picture, file);
            return (new ReviewItem(ReviewItem.SceneNew, "a", "新增场景", picture.PixelHash(), new Tolerance(2, 0.0005)), new Dictionary<string, string> { ["a"] = file });
        }
    }

    [Fact]
    public void OutcomePutsFailuresBeforeReview()
    {
        Assert.Equal((0, 1, 1, 2), (Program.Outcome(0, 0), Program.Outcome(1, 0), Program.Outcome(2, 3), Program.Outcome(0, 3)));
    }

    [Fact]
    public void ReviewPageListsTextChangesAndEscapesThem()
    {
        var scene = new SceneResult { Name = "a", Status = SceneResult.Differs, CurrentPicture = "scenes/a/current/frame.png", ReferencePicture = "scenes/a/reference.png", DiffPicture = "scenes/a/diff.png", Tolerance = new Tolerance(2, 0.001), Diff = new ImageDiffResult(true, 10, 100, 40, 1.5, 1, 2, 3, 4) };
        var quiet = new SceneResult { Name = "quiet_one", Status = SceneResult.Same };
        var items = new List<ReviewItem> { new(ReviewItem.TunedChanged, "a.params　x", "值 <1> → 2"), new(ReviewItem.PictureDiffers, "a", "差异像素 10%", "h") };
        var html = ReviewPage.Render(new ReviewPageInput("claude/x", "master", "0123456789abcdef", new GpuIdentity("GPU", "Vulkan", "1.2"), "f00d", "C:/cache", items, [scene, quiet]));
        Assert.Contains("待核对 2 项", html);
        Assert.Contains("值 &lt;1&gt; → 2", html);
        Assert.Contains("tools/gate.ps1 -Approve f00d", html);
        Assert.Contains("scenes/a/diff.png", html);
        Assert.Contains("差异像素 10%（容差 0.1%）", html);
        Assert.Contains("不用看的场景：quiet_one", html);
    }
}
