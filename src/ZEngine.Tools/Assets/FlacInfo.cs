using System.Buffers.Binary;

namespace ZEngine.Tools.Assets;

/// <summary>The format of a <c>.flac</c> file as its first block (STREAMINFO) states it; nothing is decoded. <paramref name="Samples"/> is 0 when the file does not say.</summary>
internal readonly record struct FlacInfo(int SampleRate, int Channels, int Bits, long Samples)
{
    private const int InfoStart = 18;

    public float Seconds => SampleRate > 0 ? (float)Samples / SampleRate : 0f;

    /// <summary>Reads the head of a file; throws <see cref="FormatException"/> when it is not FLAC.</summary>
    public static FlacInfo Read(string path)
    {
        using var stream = File.OpenRead(path);
        var head = new byte[InfoStart + 8];
        // "fLaC", then a block header whose low seven type bits are 0 for STREAMINFO.
        if (stream.ReadAtLeast(head, head.Length, false) < head.Length || !head.AsSpan(0, 4).SequenceEqual("fLaC"u8) || (head[4] & 0x7F) != 0)
            throw new FormatException("not a FLAC file");
        // 20 bits sample rate, 3 bits channels - 1, 5 bits per sample - 1, 36 bits sample count.
        var bits = BinaryPrimitives.ReadUInt64BigEndian(head.AsSpan(InfoStart));
        return new FlacInfo((int)(bits >> 44), (int)((bits >> 41) & 7) + 1, (int)((bits >> 36) & 31) + 1, (long)(bits & 0xFFFFFFFFFUL));
    }
}
