using System.Text;

namespace ZEngine.Core;

/// <summary>64-bit FNV-1a. Not cryptographic; used for state hashes, where it only has to detect differences.</summary>
public static class Fnv1a64
{
    public const ulong OffsetBasis = 0xCBF29CE484222325UL;
    public const ulong Prime = 0x00000100000001B3UL;

    /// <summary>Hashes <paramref name="data"/>; pass a previous result as <paramref name="hash"/> to continue it.</summary>
    public static ulong Hash(ReadOnlySpan<byte> data, ulong hash = OffsetBasis)
    {
        foreach (var value in data)
        {
            hash ^= value;
            hash *= Prime;
        }
        return hash;
    }

    /// <summary>Hashes the UTF-8 bytes of <paramref name="text"/>.</summary>
    public static ulong Hash(string text) => Hash(Encoding.UTF8.GetBytes(text));
}
