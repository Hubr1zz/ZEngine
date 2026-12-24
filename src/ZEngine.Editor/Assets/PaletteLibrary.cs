using System.Numerics;
using ZEngine.Render;

namespace ZEngine.Editor;

/// <summary>A palette file as the panels show it.</summary>
/// <param name="Palette">Null when the file is missing or broken.</param>
/// <param name="Strip">The middle color of its first rows, sRGB.</param>
/// <param name="Main">What the strip looks like from afar, bright and strong enough to tell palettes apart over the picture.</param>
internal sealed record PaletteInfo(Palette? Palette, string Error, Vector4[] Strip, Vector4 Main)
{
    /// <summary>More colors would be too narrow to tell apart.</summary>
    private const int MostColors = 8;

    /// <summary>Where on a row its color is looked up: lit, but not the brightest.</summary>
    private const float Middle = 0.6f;

    public static PaletteInfo Of(Palette palette)
    {
        // The rows of the air are no surfaces.
        var colors = palette.Rows.Where(row => !row.Secondary && row.Name is not ("fog" or "vol_sun" or "vol_lamp")).Take(MostColors).Select(row => new Vector4(row.SampleSrgb(Middle), 1f)).ToArray();
        if (colors.Length == 0)
            return new PaletteInfo(palette, "", [], new Vector4(0.5f, 0.5f, 0.5f, 1f));
        return new PaletteInfo(palette, "", colors, Strong(colors.Aggregate(Vector4.Zero, (sum, color) => sum + color) / colors.Length));
    }

    private static Vector4 Strong(Vector4 color)
    {
        var grey = (color.X + color.Y + color.Z) / 3f;
        var pure = Vector4.Max(Vector4.Lerp(new Vector4(grey), color, 3f), new Vector4(0.02f));
        return (pure * (0.95f / MathF.Max(pure.X, MathF.Max(pure.Y, pure.Z)))) with { W = 1f };
    }
}

/// <summary>The palette files the panels have asked for, read once and again when they change on disk. Asked every frame, so answers come from memory.</summary>
internal sealed class PaletteLibrary(string assetRoot)
{
    private const string Extension = ".palette";

    private readonly Dictionary<string, (PaletteInfo Info, DateTime Written, long Length)> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Changes when a file did.</summary>
    public int Version { get; private set; }

    public bool Knows(string reference) => reference.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <param name="reference">Path from the asset root, as in scene text.</param>
    public PaletteInfo Get(string reference)
    {
        if (_files.TryGetValue(reference, out var known))
            return known.Info;
        var read = Read(reference);
        _files.Add(reference, read);
        return read.Info;
    }

    /// <summary>Looks for changed files; true when there are some.</summary>
    public bool Poll()
    {
        string[]? changed = null;
        foreach (var (reference, file) in _files)
        {
            if (StampOf(reference) != (file.Written, file.Length))
                changed = [.. changed ?? [], reference];
        }
        if (changed == null)
            return false;
        foreach (var reference in changed)
            _files[reference] = Read(reference);
        Version++;
        return true;
    }

    private (PaletteInfo Info, DateTime Written, long Length) Read(string reference)
    {
        var (written, length) = StampOf(reference);
        try
        {
            return (PaletteInfo.Of(PaletteFile.Load(Path.Combine(assetRoot, reference))), written, length);
        }
        catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException)
        {
            return (new PaletteInfo(null, e.Message, [], Vector4.One), written, length);
        }
    }

    private (DateTime Written, long Length) StampOf(string reference)
    {
        var file = new FileInfo(Path.Combine(assetRoot, reference));
        return file.Exists ? (file.LastWriteTimeUtc, file.Length) : default;
    }
}
