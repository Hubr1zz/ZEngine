using System.Buffers.Binary;

namespace ZEngine.Audio;

/// <summary>Writes 16-bit PCM wav files (offline mixes, test inputs).</summary>
public static class WavFile
{
    private const int HeaderBytes = 44;

    public static byte[] Encode(ReadOnlySpan<float> frames, int channels, int sampleRate)
    {
        var bytes = new byte[HeaderBytes + frames.Length * 2];
        var header = bytes.AsSpan();
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], bytes.Length - 8);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], 16);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], frames.Length * 2);
        for (var i = 0; i < frames.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(header[(HeaderBytes + i * 2)..], (short)MathF.Round(Math.Clamp(frames[i], -1f, 1f) * short.MaxValue));
        return bytes;
    }

    public static void Write(string path, ReadOnlySpan<float> frames, int channels, int sampleRate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllBytes(path, Encode(frames, channels, sampleRate));
    }
}
