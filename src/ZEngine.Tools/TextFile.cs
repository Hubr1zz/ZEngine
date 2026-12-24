using System.Text;
using ZEngine.Core;

namespace ZEngine.Tools;

/// <summary>Text files that a panel rewrites: with their byte order mark as it was, and never half written.</summary>
internal static class TextFile
{
    private static readonly byte[] _utf8Bom = [0xEF, 0xBB, 0xBF];

    public static string Read(string path, out bool hasBom)
    {
        var bytes = File.ReadAllBytes(path);
        hasBom = bytes.AsSpan().StartsWith(_utf8Bom);
        return Encoding.UTF8.GetString(hasBom ? bytes[_utf8Bom.Length..] : bytes);
    }

    public static void Write(string path, string text, bool hasBom)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(hasBom));
        try
        {
            SafeFile.Move(temp, path, true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }
}
