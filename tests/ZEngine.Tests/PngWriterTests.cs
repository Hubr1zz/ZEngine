using System.Buffers.Binary;
using System.IO.Compression;
using ZEngine.Core;

namespace ZEngine.Tests;

public sealed class PngWriterTests
{
    [Fact]
    public void Writes2x2RgbaWithValidChunksAndPixels()
    {
        byte[] pixels =
        [
            255, 0, 0, 255,    0, 255, 0, 255,
            0, 0, 255, 255,    10, 20, 30, 40,
        ];
        using var stream = new MemoryStream();
        PngWriter.Write(stream, 2, 2, pixels);
        var png = stream.ToArray();

        Assert.True(png.AsSpan(0, 8).SequenceEqual(PngWriter.Signature));
        var chunks = ReadChunks(png);
        Assert.Equal(["IHDR", "IDAT", "IEND"], chunks.Select(c => c.Type).ToArray());

        var header = chunks[0].Data;
        Assert.Equal(13, header.Length);
        Assert.Equal(2, BinaryPrimitives.ReadInt32BigEndian(header));
        Assert.Equal(2, BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4)));
        Assert.Equal(8, header[8]);  // bit depth
        Assert.Equal(6, header[9]);  // RGBA
        Assert.Equal(0, header[12]); // no interlace

        using var zlib = new ZLibStream(new MemoryStream(chunks[1].Data), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zlib.CopyTo(raw);
        var scanlines = raw.ToArray();
        Assert.Equal(2 * (1 + 2 * 4), scanlines.Length);
        Assert.Equal(0, scanlines[0]);
        Assert.Equal(0, scanlines[9]);
        Assert.True(scanlines.AsSpan(1, 8).SequenceEqual(pixels.AsSpan(0, 8)));
        Assert.True(scanlines.AsSpan(10, 8).SequenceEqual(pixels.AsSpan(8, 8)));
    }

    [Fact]
    public void CrcMatchesKnownIendValue()
    {
        Assert.Equal(0xAE426082u, PngWriter.Crc("IEND"u8, []));
    }

    private static List<(string Type, byte[] Data)> ReadChunks(byte[] png)
    {
        var chunks = new List<(string, byte[])>();
        var offset = 8;
        while (offset < png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(offset));
            var type = png.AsSpan(offset + 4, 4);
            var data = png.AsSpan(offset + 8, length);
            var crc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset + 8 + length));
            Assert.Equal(PngWriter.Crc(type, data), crc);
            chunks.Add((System.Text.Encoding.ASCII.GetString(type), data.ToArray()));
            offset += 12 + length;
        }
        return chunks;
    }
}
