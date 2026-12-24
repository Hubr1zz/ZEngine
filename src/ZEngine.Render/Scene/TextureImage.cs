using System.Numerics;
using StbImageSharp;

namespace ZEngine.Render;

/// <summary>What a texture holds; the import policy (<see cref="TextureImage.FormatFor"/>) picks its GPU format from it.</summary>
public enum TextureUsage
{
    /// <summary>sRGB color (base color, atlases with color).</summary>
    Color,
    /// <summary>Tangent-space normal map (xy carry the data; a later BC5 import may drop z).</summary>
    Normal,
    /// <summary>Linear data: occlusion, ORM, masks.</summary>
    Data,
}

/// <summary>GPU format of an imported texture. The BC formats are reserved: the importer does not produce them yet.</summary>
public enum TextureFormat
{
    Rgba8UnormSrgb,
    Rgba8Unorm,
    Bc7UnormSrgb,
    Bc5Unorm,
}

/// <summary>
/// Decoded RGBA8 image with its full CPU-generated mip chain (2x2 box filter; sRGB images are filtered in linear space).
/// </summary>
public sealed class TextureImage
{
    private static readonly float[] SrgbToLinearTable = BuildSrgbTable();

    private TextureImage(string name, TextureUsage usage, List<byte[]> mips, int width, int height)
    {
        var isSrgb = usage == TextureUsage.Color;
        Name = name;
        Usage = usage;
        Format = FormatFor(usage);
        Mips = mips;
        Width = width;
        Height = height;
        var last = mips[^1];
        var average = Vector4.Zero;
        for (var i = 0; i < last.Length; i += 4)
            average += new Vector4(ToLinear(last[i], isSrgb), ToLinear(last[i + 1], isSrgb), ToLinear(last[i + 2], isSrgb), last[i + 3] / 255f);
        AverageLinear = average / (last.Length / 4);
    }

    public string Name { get; }

    /// <summary>Image file this was decoded from (texture hot reload watches it); null for embedded or generated images.</summary>
    public string? SourcePath { get; set; }

    /// <summary>Decodes <see cref="SourcePath"/> again with the same processing; null when the image cannot be reloaded.</summary>
    public Func<TextureImage>? Reload { get; set; }

    public TextureUsage Usage { get; }

    /// <summary>GPU format chosen by the import policy; <see cref="Mips"/> hold data in this format.</summary>
    public TextureFormat Format { get; }

    /// <summary>Color data (sRGB format); otherwise linear data such as normals or ORM.</summary>
    public bool IsSrgb => Usage == TextureUsage.Color;

    public int Width { get; }

    public int Height { get; }

    /// <summary>Mip 0 first; level i is max(1, Width >> i) x max(1, Height >> i), tightly packed RGBA8.</summary>
    public IReadOnlyList<byte[]> Mips { get; }

    /// <summary>Linear average color of the whole image (from the 1x1 mip).</summary>
    public Vector4 AverageLinear { get; }

    public static int MipCount(int width, int height) => 32 - int.LeadingZeroCount(Math.Max(width, height));

    public static (int Width, int Height) MipSize(int width, int height, int level) => (Math.Max(1, width >> level), Math.Max(1, height >> level));

    /// <summary>
    /// Import policy: the GPU format for a usage. Everything is RGBA8 for now; switching to BC7 (color) / BC5 (normal)
    /// changes only this method and the encoder, not the callers.
    /// </summary>
    public static TextureFormat FormatFor(TextureUsage usage) => usage == TextureUsage.Color ? TextureFormat.Rgba8UnormSrgb : TextureFormat.Rgba8Unorm;

    /// <summary>Size of an image file, from its header only.</summary>
    public static (int Width, int Height) ReadSize(string path)
    {
        using var stream = File.OpenRead(path);
        var info = ImageInfo.FromStream(stream) ?? throw new InvalidDataException($"{path}: not an image that can be read");
        return (info.Width, info.Height);
    }

    /// <summary>Decodes PNG/JPEG bytes (StbImageSharp) and builds all mips.</summary>
    public static TextureImage Decode(string name, ReadOnlySpan<byte> encoded, TextureUsage usage)
    {
        var image = ImageResult.FromMemory(encoded.ToArray(), ColorComponents.RedGreenBlueAlpha);
        return FromRgba(name, image.Data, image.Width, image.Height, usage);
    }

    /// <summary>Color (sRGB) when <paramref name="isSrgb"/>, else linear data.</summary>
    public static TextureImage Decode(string name, ReadOnlySpan<byte> encoded, bool isSrgb) => Decode(name, encoded, isSrgb ? TextureUsage.Color : TextureUsage.Data);

    /// <summary>Color (sRGB) when <paramref name="isSrgb"/>, else linear data.</summary>
    public static TextureImage FromRgba(string name, byte[] rgba, int width, int height, bool isSrgb) => FromRgba(name, rgba, width, height, isSrgb ? TextureUsage.Color : TextureUsage.Data);

    public static TextureImage FromRgba(string name, byte[] rgba, int width, int height, TextureUsage usage)
    {
        var isSrgb = usage == TextureUsage.Color;
        if (rgba.Length != width * height * 4)
            throw new ArgumentException($"{name}: expected {width * height * 4} bytes, got {rgba.Length}", nameof(rgba));
        var count = MipCount(width, height);
        var mips = new List<byte[]>(count) { rgba };
        for (var level = 1; level < count; level++)
        {
            var (sourceWidth, sourceHeight) = MipSize(width, height, level - 1);
            mips.Add(Downsample(mips[level - 1], sourceWidth, sourceHeight, isSrgb));
        }
        return new TextureImage(name, usage, mips, width, height);
    }

    /// <summary>An image whose mips are already built, in the format of <paramref name="usage"/> (derived data read back).</summary>
    public static TextureImage FromMips(string name, TextureUsage usage, List<byte[]> mips, int width, int height)
    {
        if (mips.Count != MipCount(width, height))
            throw new ArgumentException($"{name}: expected {MipCount(width, height)} mips, got {mips.Count}", nameof(mips));
        return new TextureImage(name, usage, mips, width, height);
    }

    private static byte[] Downsample(byte[] source, int width, int height, bool isSrgb)
    {
        var targetWidth = Math.Max(1, width / 2);
        var targetHeight = Math.Max(1, height / 2);
        var target = new byte[targetWidth * targetHeight * 4];
        for (var y = 0; y < targetHeight; y++)
        {
            var y0 = Math.Min(y * 2, height - 1);
            var y1 = Math.Min(y * 2 + 1, height - 1);
            for (var x = 0; x < targetWidth; x++)
            {
                var x0 = Math.Min(x * 2, width - 1);
                var x1 = Math.Min(x * 2 + 1, width - 1);
                var a = (y0 * width + x0) * 4;
                var b = (y0 * width + x1) * 4;
                var c = (y1 * width + x0) * 4;
                var d = (y1 * width + x1) * 4;
                var o = (y * targetWidth + x) * 4;
                for (var channel = 0; channel < 4; channel++)
                {
                    // Alpha is always linear.
                    var srgb = isSrgb && channel < 3;
                    var sum = ToLinear(source[a + channel], srgb) + ToLinear(source[b + channel], srgb) + ToLinear(source[c + channel], srgb) + ToLinear(source[d + channel], srgb);
                    target[o + channel] = FromLinear(sum * 0.25f, srgb);
                }
            }
        }
        return target;
    }

    private static float ToLinear(byte value, bool srgb)
    {
        if (srgb)
            return SrgbToLinearTable[value];
        return value / 255f;
    }

    private static byte FromLinear(float value, bool srgb)
    {
        var encoded = value;
        if (srgb)
            encoded = value <= 0.0031308f ? value * 12.92f : 1.055f * MathF.Pow(value, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp(MathF.Round(encoded * 255f), 0f, 255f);
    }

    private static float[] BuildSrgbTable()
    {
        var table = new float[256];
        for (var i = 0; i < 256; i++)
        {
            var c = i / 255f;
            table[i] = c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }
        return table;
    }
}
