using Microsoft.Win32;

namespace ZEngine.UI;

/// <summary>Finds installed fonts by the name Windows shows, such as <c>Microsoft YaHei UI</c> or <c>Segoe UI Bold</c>.</summary>
internal static class SystemFonts
{
    private const string FontsKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts";

    private static Dictionary<string, (string Path, int Face)>? _fonts;

    /// <summary>The file of a font and its number in it (a <c>.ttc</c> holds several).</summary>
    public static bool TryFind(string name, out string path, out int face)
    {
        _fonts ??= ReadInstalled();
        var known = _fonts.TryGetValue(name, out var font);
        (path, face) = font;
        return known && File.Exists(path);
    }

    private static Dictionary<string, (string Path, int Face)> ReadInstalled()
    {
        var fonts = new Dictionary<string, (string Path, int Face)>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows())
            return fonts;
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        // Fonts a user installed for themselves stand with their full path.
        foreach (var hive in (ReadOnlySpan<RegistryKey>)[Registry.LocalMachine, Registry.CurrentUser])
        {
            using var key = hive.OpenSubKey(FontsKey);
            if (key == null)
                continue;
            foreach (var entry in key.GetValueNames())
            {
                if (key.GetValue(entry) is not string file)
                    continue;
                // "Microsoft YaHei & Microsoft YaHei UI (TrueType)": the fonts of one file in order.
                var kind = entry.LastIndexOf(" (", StringComparison.Ordinal);
                var names = (kind < 0 ? entry : entry[..kind]).Split(" & ");
                for (var i = 0; i < names.Length; i++)
                    fonts.TryAdd(names[i].Trim(), (Path.Combine(folder, file), i));
            }
        }
        return fonts;
    }
}
