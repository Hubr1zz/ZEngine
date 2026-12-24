using ZEngine.Tools;

namespace ZEngine.Tests;

/// <summary>Feedback panel helpers that need no GPU: the screenshot thumbnail and the position text.</summary>
public sealed class FeedbackPanelTests
{
    private static byte[] Solid(int width, int height, Func<int, int, (byte R, byte G, byte B, byte A)> color)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (r, g, b, a) = color(x, y);
                var i = (y * width + x) * 4;
                (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (r, g, b, a);
            }
        }
        return pixels;
    }

    [Theory]
    [InlineData(1280, 720, 240f, 180f, 240, 135)]
    [InlineData(720, 1280, 240f, 180f, 101, 180)]
    [InlineData(1280, 720, 360f, 270f, 360, 202)]
    [InlineData(100, 50, 240f, 180f, 100, 50)]
    [InlineData(4000, 2, 240f, 180f, 240, 1)]
    public void FitKeepsAspectInsideTheBoxAndNeverUpscales(int width, int height, float maxWidth, float maxHeight, int expectedWidth, int expectedHeight)
    {
        Assert.Equal((expectedWidth, expectedHeight), ImageScale.Fit(width, height, maxWidth, maxHeight));
    }

    [Fact]
    public void DownscaleAveragesEachBlockAndIsOpaque()
    {
        // Left half black, right half white, alpha 0 as a window surface may deliver it.
        var source = Solid(8, 4, (x, _) => x < 4 ? ((byte)0, (byte)0, (byte)0, (byte)0) : ((byte)255, (byte)255, (byte)255, (byte)0));
        var half = ImageScale.Downscale(source, 8, 4, 4, 2);
        Assert.Equal(4 * 2 * 4, half.Length);
        Assert.Equal([0, 0, 0, 255], half[..4]);
        Assert.Equal([255, 255, 255, 255], half[^4..]);

        // 8 -> 1 wide: every source pixel counts once.
        var one = ImageScale.Downscale(source, 8, 4, 1, 1);
        Assert.Equal([128, 128, 128, 255], one);
    }

    [Fact]
    public void DownscaleToTheSameSizeCopiesColors()
    {
        var source = Solid(3, 2, (x, y) => ((byte)(x * 40), (byte)(y * 90), 7, 255));
        Assert.Equal(source, ImageScale.Downscale(source, 3, 2, 3, 2));
    }

    [Fact]
    public void DownscaleCoversUnevenRatios()
    {
        // 5 -> 2 columns: blocks of 2 and 3 pixels; a channel that is x * 10 averages to 5 and 30.
        var source = Solid(5, 1, (x, _) => ((byte)(x * 10), 0, 0, 255));
        var scaled = ImageScale.Downscale(source, 5, 1, 2, 1);
        Assert.Equal(5, scaled[0]);
        Assert.Equal(30, scaled[4]);
    }

    [Fact]
    public void DownscaleRejectsBadSizes()
    {
        var source = new byte[4 * 4 * 4];
        Assert.Throws<ArgumentException>(() => ImageScale.Downscale(source, 4, 4, 5, 4));
        Assert.Throws<ArgumentException>(() => ImageScale.Downscale(source, 4, 4, 0, 1));
        Assert.Throws<ArgumentException>(() => ImageScale.Downscale(source, 4, 3, 2, 2));
    }

    [Theory]
    [InlineData(1.254f, "1.25")]
    [InlineData(-3.14159f, "-3.14")]
    [InlineData(-0.004f, "0.00")]
    [InlineData(0f, "0.00")]
    [InlineData(-0.006f, "-0.01")]
    public void CoordinateHasTwoDecimalsAndNoNegativeZero(float value, string expected)
    {
        Assert.Equal(expected, FeedbackPanel.Coordinate(value));
    }
}
