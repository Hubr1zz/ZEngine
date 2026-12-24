using System.Security.Cryptography;
using StbImageSharp;
using ZEngine.Core;

namespace ZCompare;

/// <summary>8-bit RGBA picture, rows top to bottom.</summary>
internal sealed record Picture(int Width, int Height, byte[] Rgba)
{
    public static Picture Load(string path)
    {
        var image = ImageResult.FromMemory(File.ReadAllBytes(path), ColorComponents.RedGreenBlueAlpha);
        return new Picture(image.Width, image.Height, image.Data);
    }

    /// <summary>Hash of size and pixels (not of the PNG bytes), so it survives a different encoder.</summary>
    public string PixelHash()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(BitConverter.GetBytes(Width));
        hash.AppendData(BitConverter.GetBytes(Height));
        hash.AppendData(Rgba);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}

/// <summary>
/// Result of a per-pixel comparison. <see cref="DifferingPixels"/> counts pixels beyond the channel tolerance;
/// <see cref="MaxDelta"/> and <see cref="MeanDelta"/> are over all pixels (largest channel difference per pixel, 0..255).
/// The box is the bounding rectangle of the differing pixels (all zero when none differ).
/// </summary>
internal sealed record ImageDiffResult(bool SameSize, long DifferingPixels, long TotalPixels, int MaxDelta, double MeanDelta, int BoxX, int BoxY, int BoxWidth, int BoxHeight)
{
    /// <summary>The difference score: share of pixels beyond the channel tolerance, 0..1 (1 when the sizes differ).</summary>
    public double Fraction => SameSize && TotalPixels > 0 ? (double)DifferingPixels / TotalPixels : 1;

    public bool Within(Tolerance tolerance) => SameSize && Fraction <= tolerance.Pixels;
}

internal static class ImageDiff
{
    /// <summary>
    /// Compares two pictures pixel by pixel. <paramref name="diff"/> is the current picture dimmed to grey with the
    /// differing pixels in magenta (brighter = larger difference); null when the sizes differ.
    /// </summary>
    public static ImageDiffResult Compare(Picture reference, Picture current, int channelTolerance, out Picture? diff)
    {
        diff = null;
        if (reference.Width != current.Width || reference.Height != current.Height)
            return new ImageDiffResult(false, 0, 0, 0, 0, 0, 0, 0, 0);
        var width = current.Width;
        var height = current.Height;
        var output = new byte[width * height * 4];
        long differing = 0;
        long sum = 0;
        var max = 0;
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var delta = 0;
                for (var channel = 0; channel < 4; channel++)
                    delta = Math.Max(delta, Math.Abs(reference.Rgba[i + channel] - current.Rgba[i + channel]));
                sum += delta;
                max = Math.Max(max, delta);
                var grey = (byte)((current.Rgba[i] * 77 + current.Rgba[i + 1] * 150 + current.Rgba[i + 2] * 29) >> 10);
                output[i] = output[i + 1] = output[i + 2] = grey;
                output[i + 3] = 255;
                if (delta <= channelTolerance)
                    continue;
                differing++;
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
                var strength = (byte)Math.Min(255, 128 + delta * 2);
                output[i] = strength;
                output[i + 1] = 0;
                output[i + 2] = (byte)(strength * 3 / 4);
            }
        }
        diff = new Picture(width, height, output);
        long total = (long)width * height;
        if (differing == 0)
            return new ImageDiffResult(true, 0, total, max, (double)sum / total, 0, 0, 0, 0);
        return new ImageDiffResult(true, differing, total, max, (double)sum / total, minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    public static void Save(Picture picture, string path) => PngWriter.Write(path, picture.Width, picture.Height, picture.Rgba);
}
