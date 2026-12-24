using System.Text;
using SDL;
using static SDL.SDL3;
using static SDL.SDL3_ttf;

namespace ZEngine.UI;

/// <summary>A character in the glyph atlas: its pixels, and where they go relative to the pen at the top of the line.</summary>
internal readonly record struct UiGlyph(int X, int Y, int Width, int Height, int Left, int Top, int Advance, int Font);

/// <summary>
/// Loads the fonts a style names (SDL3_ttf), rasterizes characters on demand at the exact pixel size and packs them into
/// one 8-bit atlas, which <see cref="UiRenderer"/> copies to the GPU. A character missing in the first font is taken from
/// the next one. No shaping: good for Chinese and Latin text, not for Arabic or Indic scripts.
/// </summary>
public sealed unsafe class UiFonts : IUiFonts, IDisposable
{
    private const int FirstAtlasSize = 1024;
    private const int MaxAtlasSize = 4096;

    private readonly string? _root;
    private readonly TextWriter _log;
    private readonly List<(string Path, int Face)> _files = [];
    private readonly Dictionary<(int File, int Size), nint> _open = [];
    private readonly Dictionary<(bool Strong, int Size, int Rune), UiGlyph> _glyphs = [];
    private readonly HashSet<string> _toldMissing = new(StringComparer.OrdinalIgnoreCase);
    private int[] _body = [];
    private int[] _strong = [];
    private UiStyle? _style;
    private int _shelfX;

    /// <summary>Rows that changed since <see cref="TakeChanged"/>.</summary>
    private (int First, int End) _changed = (0, FirstAtlasSize);
    private int _shelfY;
    private int _shelfHeight;

    /// <param name="root">Folder that font files in the style are relative to (the repository root).</param>
    public UiFonts(string? root, TextWriter log)
    {
        if (!TTF_Init())
            throw new InvalidOperationException($"TTF_Init failed: {SDL_GetError()}");
        _root = root;
        _log = log;
    }

    /// <summary>Goes up when the atlas was emptied (full, or other fonts): texture coordinates handed out before are void.</summary>
    internal int Generation { get; private set; }

    internal int AtlasSize { get; private set; } = FirstAtlasSize;

    /// <summary>Coverage, one byte per pixel, <see cref="AtlasSize"/> squared.</summary>
    internal byte[] Pixels { get; private set; } = new byte[FirstAtlasSize * FirstAtlasSize];

    /// <summary>Takes the fonts of another style (hot reload); nothing happens while they are the same.</summary>
    public void Use(UiStyle style)
    {
        if (_style != null && _style.BodyFonts.SequenceEqual(style.BodyFonts) && _style.StrongFonts.SequenceEqual(style.StrongFonts))
            return;
        _style = style;
        _body = Find(style.BodyFonts, "font.family.body");
        _strong = Find(style.StrongFonts, "font.family.strong");
        Reset(AtlasSize);
    }

    public float Advance(bool strong, int size, int rune, int previous)
    {
        var glyph = Glyph(strong, size, rune);
        if (previous == 0 || glyph.Font < 0)
            return glyph.Advance;
        if (Glyph(strong, size, previous).Font != glyph.Font)
            return glyph.Advance;
        int kerning;
        return TTF_GetGlyphKerning(Open(glyph.Font, size), (uint)previous, (uint)rune, &kerning) ? glyph.Advance + kerning : glyph.Advance;
    }

    public float LineHeight(bool strong, int size)
    {
        var files = strong ? _strong : _body;
        return files.Length == 0 ? size * 1.25f : TTF_GetFontHeight(Open(files[0], size));
    }

    /// <summary>The atlas entry of a character, rasterized on first use.</summary>
    internal UiGlyph Glyph(bool strong, int size, int rune)
    {
        if (_glyphs.TryGetValue((strong, size, rune), out var glyph))
            return glyph;
        glyph = Rasterize(strong ? _strong : _body, size, rune);
        _glyphs[(strong, size, rune)] = glyph;
        return glyph;
    }

    /// <summary>Rows of <see cref="Pixels"/> to copy to the GPU again; false when nothing changed.</summary>
    internal bool TakeChanged(out int firstRow, out int rows)
    {
        firstRow = _changed.First;
        rows = _changed.End - _changed.First;
        _changed = (int.MaxValue, 0);
        if (rows > 0)
            return true;
        rows = 0;
        return false;
    }

    private int[] Find(IReadOnlyList<string> names, string key)
    {
        var found = new List<int>();
        foreach (var name in names)
        {
            string path;
            int face;
            if (name.Contains('/') || name.Contains('\\'))
            {
                (path, face) = (Path.GetFullPath(Path.Combine(_root ?? "", name)), 0);
                if (!File.Exists(path))
                {
                    if (_toldMissing.Add(name))
                        _log.WriteLine($"ui: font file {name} ({key}) not found");
                    continue;
                }
            }
            else if (!SystemFonts.TryFind(name, out path, out face))
            {
                continue;
            }
            var index = _files.IndexOf((path, face));
            if (index < 0)
            {
                index = _files.Count;
                _files.Add((path, face));
            }
            if (Open(index, 16) != null)
                found.Add(index);
        }
        if (found.Count == 0)
            _log.WriteLine($"ui: none of the fonts in {key} is installed: {string.Join(", ", names)}; text will not show");
        return [.. found];
    }

    private TTF_Font* Open(int file, int size)
    {
        if (_open.TryGetValue((file, size), out var known))
            return (TTF_Font*)known;
        var (path, face) = _files[file];
        var properties = SDL_CreateProperties();
        SDL_SetStringProperty(properties, TTF_PROP_FONT_CREATE_FILENAME_STRING, path);
        SDL_SetFloatProperty(properties, TTF_PROP_FONT_CREATE_SIZE_FLOAT, size);
        SDL_SetNumberProperty(properties, TTF_PROP_FONT_CREATE_FACE_NUMBER, face);
        var font = TTF_OpenFontWithProperties(properties);
        SDL_DestroyProperties(properties);
        if (font == null)
            _log.WriteLine($"ui: font {path} cannot be opened: {SDL_GetError()}");
        else
            TTF_SetFontHinting(font, TTF_HintingFlags.TTF_HINTING_LIGHT);
        _open[(file, size)] = (nint)font;
        return font;
    }

    private UiGlyph Rasterize(int[] files, int size, int rune)
    {
        foreach (var file in files)
        {
            var font = Open(file, size);
            if (font == null || !TTF_FontHasGlyph(font, (uint)rune))
                continue;
            int left, right, bottom, top, advance;
            if (!TTF_GetGlyphMetrics(font, (uint)rune, &left, &right, &bottom, &top, &advance))
                continue;
            TTF_ImageType kind;
            var image = Rune.TryCreate(rune, out var character) && Rune.IsWhiteSpace(character) ? null : TTF_GetGlyphImage(font, (uint)rune, &kind);
            if (image == null)
                return new UiGlyph(0, 0, 0, 0, 0, 0, advance, file);
            var (x, y) = Place(image->w, image->h);
            Copy(image, x, y);
            var glyph = new UiGlyph(x, y, image->w, image->h, left, TTF_GetFontAscent(Open(files[0], size)) - top, advance, file);
            SDL_DestroySurface(image);
            return glyph;
        }
        // No font has it: a gap shows that something is missing without stopping the game.
        return new UiGlyph(0, 0, 0, 0, 0, 0, size / 2, -1);
    }

    // Shelf packing with one pixel between glyphs. A full atlas starts over, larger.
    private (int X, int Y) Place(int width, int height)
    {
        if (_shelfX + width + 1 > AtlasSize)
        {
            _shelfY += _shelfHeight + 1;
            _shelfX = 1;
            _shelfHeight = 0;
        }
        if (_shelfY + height + 1 > AtlasSize)
        {
            if (width + 2 > MaxAtlasSize || height + 2 > MaxAtlasSize)
                throw new InvalidOperationException($"a {width} x {height} glyph does not fit the atlas");
            Reset(Math.Min(AtlasSize * 2, MaxAtlasSize));
            return Place(width, height);
        }
        var place = (_shelfX, _shelfY);
        _shelfX += width + 1;
        _shelfHeight = Math.Max(_shelfHeight, height);
        return place;
    }

    private void Copy(SDL_Surface* image, int x, int y)
    {
        // TTF_IMAGE_ALPHA: white ARGB pixels with the coverage in the alpha byte.
        for (var row = 0; row < image->h; row++)
        {
            var source = (byte*)image->pixels + row * image->pitch;
            var target = (y + row) * AtlasSize + x;
            for (var column = 0; column < image->w; column++)
                Pixels[target + column] = source[column * 4 + 3];
        }
        _changed = (Math.Min(_changed.First, y), Math.Max(_changed.End, y + image->h));
    }

    private void Reset(int size)
    {
        if (size != AtlasSize)
            Pixels = new byte[size * size];
        else
            Array.Clear(Pixels);
        AtlasSize = size;
        _glyphs.Clear();
        (_shelfX, _shelfY, _shelfHeight) = (1, 1, 0);
        _changed = (0, size);
        Generation++;
        // Sizes passed while a window is dragged larger pile up; they are opened again when needed.
        foreach (var font in _open.Values)
        {
            if (font != 0)
                TTF_CloseFont((TTF_Font*)font);
        }
        _open.Clear();
    }

    public void Dispose()
    {
        foreach (var font in _open.Values)
        {
            if (font != 0)
                TTF_CloseFont((TTF_Font*)font);
        }
        _open.Clear();
        TTF_Quit();
    }
}
