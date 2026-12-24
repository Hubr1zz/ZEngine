namespace ZEngine.Tools;

/// <summary>CPU downscale of RGBA8 screenshots for thumbnails in tool panels (the UI sampler has no mipmaps).</summary>
internal static class ImageScale
{
    /// <summary>Largest size with the aspect of <paramref name="width"/> x <paramref name="height"/> inside the box; never larger than the source.</summary>
    public static (int Width, int Height) Fit(int width, int height, float maxWidth, float maxHeight)
    {
        var scale = MathF.Min(1f, MathF.Min(maxWidth / width, maxHeight / height));
        return (Math.Max(1, (int)MathF.Round(width * scale)), Math.Max(1, (int)MathF.Round(height * scale)));
    }

    /// <summary>
    /// Box-filters tightly packed RGBA8 pixels down to <paramref name="targetWidth"/> x <paramref name="targetHeight"/>
    /// (each not above the source size). The result is opaque: a window surface's alpha is not meaningful.
    /// </summary>
    public static byte[] Downscale(ReadOnlySpan<byte> rgba, int width, int height, int targetWidth, int targetHeight)
    {
        if (width <= 0 || height <= 0 || rgba.Length != width * height * 4)
            throw new ArgumentException($"image {width} x {height} needs {width * height * 4} RGBA bytes, got {rgba.Length}", nameof(rgba));
        if (targetWidth <= 0 || targetWidth > width || targetHeight <= 0 || targetHeight > height)
            throw new ArgumentException($"target {targetWidth} x {targetHeight} must be within 1 x 1 and {width} x {height}");
        var result = new byte[targetWidth * targetHeight * 4];
        Span<long> sum = stackalloc long[3];
        for (var y = 0; y < targetHeight; y++)
        {
            var y0 = y * height / targetHeight;
            var y1 = Math.Max(y0 + 1, (y + 1) * height / targetHeight);
            for (var x = 0; x < targetWidth; x++)
            {
                var x0 = x * width / targetWidth;
                var x1 = Math.Max(x0 + 1, (x + 1) * width / targetWidth);
                sum.Clear();
                for (var sy = y0; sy < y1; sy++)
                {
                    var row = rgba.Slice((sy * width + x0) * 4, (x1 - x0) * 4);
                    for (var i = 0; i < row.Length; i += 4)
                    {
                        sum[0] += row[i];
                        sum[1] += row[i + 1];
                        sum[2] += row[i + 2];
                    }
                }
                var count = (x1 - x0) * (y1 - y0);
                var target = (y * targetWidth + x) * 4;
                result[target] = (byte)((sum[0] + count / 2) / count);
                result[target + 1] = (byte)((sum[1] + count / 2) / count);
                result[target + 2] = (byte)((sum[2] + count / 2) / count);
                result[target + 3] = 255;
            }
        }
        return result;
    }
}
