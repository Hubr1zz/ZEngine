using System.Buffers.Binary;
using Hexa.NET.ImGui;

namespace ZEngine.Tools.Kit;

/// <summary>
/// Fonts of one ImGui context: CJK body and bold, and the icon font. All are system fonts loaded at run time and never
/// committed; Dear ImGui 1.92 rasterizes glyphs on demand, so no glyph ranges are needed.
/// </summary>
internal sealed class UiFonts
{
    /// <summary>CJK fonts tried in order. Without any of them the ImGui default font is used (Latin only).</summary>
    public static readonly string[] BodyCandidates = ["C:/Windows/Fonts/msyh.ttc", "C:/Windows/Fonts/simhei.ttf", "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc", "/usr/share/fonts/noto-cjk/NotoSansCJK-Regular.ttc"];

    public static readonly string[] StrongCandidates = ["C:/Windows/Fonts/msyhbd.ttc", "/usr/share/fonts/opentype/noto/NotoSansCJK-Bold.ttc", "/usr/share/fonts/noto-cjk/NotoSansCJK-Bold.ttc"];

    public static readonly string[] IconCandidates = ["C:/Windows/Fonts/SegoeIcons.ttf", "C:/Windows/Fonts/segmdl2.ttf"];

    private UiFonts(ImFontPtr body, ImFontPtr strong, ImFontPtr icons, float lineRatio, float iconRatio)
    {
        Body = body;
        Strong = strong;
        Icons = icons;
        LineRatio = lineRatio;
        IconRatio = iconRatio;
    }

    public ImFontPtr Body { get; }

    /// <summary>Bold, for panel and group titles; the body font when there is no bold file.</summary>
    public ImFontPtr Strong { get; }

    public ImFontPtr Icons { get; }

    /// <summary>
    /// ImGui's font size is the line height (ascent + descent), the theme's is the em size as everywhere else. Line height
    /// divided by em size: 1.32 for Microsoft YaHei, so 14 point text is an 18.5 point ImGui font.
    /// </summary>
    public float LineRatio { get; }

    public float IconRatio { get; }

    /// <summary>Loads the fonts into the current context and logs which files were used.</summary>
    public static unsafe UiFonts Load(float size, TextWriter log)
    {
        var atlas = ImGui.GetIO().Fonts;
        var bodyPath = BodyCandidates.FirstOrDefault(File.Exists);
        var body = Add(atlas, bodyPath, size);
        var ratio = body.Handle == null ? 1f : ReadLineRatio(bodyPath!);
        if (body.Handle == null)
        {
            body = new ImFontPtr(atlas.AddFontDefault());
            log.WriteLine("tools: no CJK system font found, using the ImGui default font (Chinese text will not show)");
        }
        else
        {
            log.WriteLine($"tools: font {bodyPath}");
        }
        var strong = Add(atlas, StrongCandidates.FirstOrDefault(File.Exists), size);
        var iconPath = IconCandidates.FirstOrDefault(File.Exists);
        var icons = Add(atlas, iconPath, size);
        if (icons.Handle == null)
            log.WriteLine("tools: no Windows icon font found, icons will not show");
        return new UiFonts(body, strong.Handle == null ? body : strong, icons.Handle == null ? body : icons, ratio, icons.Handle == null ? ratio : ReadLineRatio(iconPath!));
    }

    private static unsafe ImFontPtr Add(ImFontAtlasPtr atlas, string? path, float size) => path == null ? default : new ImFontPtr(atlas.AddFontFromFileTTF(path, size));

    /// <summary>(ascent - descent) / unitsPerEm from the font's hhea and head tables (first font of a .ttc); 1 when unreadable.</summary>
    internal static float ReadLineRatio(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var offset = 0L;
            if (ReadUInt32(stream, 0) == 0x74746366) // 'ttcf'
                offset = ReadUInt32(stream, 12);
            var tables = ReadUInt32(stream, offset + 4) >> 16;
            var ascent = 0;
            var descent = 0;
            var unitsPerEm = 0;
            for (var i = 0; i < tables; i++)
            {
                var record = offset + 12 + i * 16;
                var tag = ReadUInt32(stream, record);
                var table = ReadUInt32(stream, record + 8);
                if (tag == 0x68656164) // 'head'
                    unitsPerEm = (int)(ReadUInt32(stream, table + 18) >> 16);
                if (tag != 0x68686561) // 'hhea'
                    continue;
                var metrics = ReadUInt32(stream, table + 4);
                ascent = (short)(metrics >> 16);
                descent = (short)(metrics & 0xFFFF);
            }
            var ratio = unitsPerEm > 0 ? (ascent - descent) / (float)unitsPerEm : 1f;
            return ratio is > 0.5f and < 3f ? ratio : 1f;
        }
        catch (IOException)
        {
            return 1f;
        }
    }

    private static uint ReadUInt32(FileStream stream, long offset)
    {
        Span<byte> bytes = stackalloc byte[4];
        stream.Position = offset;
        stream.ReadExactly(bytes);
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }
}
