# Dot-sourced by the hot reload checks: [PngProbe]::MeanDelta(a, b) / MeanValue(a) for PNGs written by ZTestbed (8-bit RGBA, filter 0).
if (-not ('PngProbe' -as [type])) {
Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.IO.Compression;
public static class PngProbe
{
    // Decodes the PNGs ZTestbed writes (8-bit RGBA, filter 0) and returns the mean absolute channel difference (0..255).
    public static double MeanDelta(string a, string b)
    {
        var x = Decode(a, out var wa, out var ha);
        var y = Decode(b, out var wb, out var hb);
        if (wa != wb || ha != hb) return 255;
        long sum = 0;
        for (var i = 0; i < x.Length; i++) sum += Math.Abs(x[i] - y[i]);
        return (double)sum / x.Length;
    }
    public static double MeanValue(string a)
    {
        var x = Decode(a, out _, out _);
        long sum = 0;
        for (var i = 0; i < x.Length; i += 4) sum += x[i] + x[i + 1] + x[i + 2];
        return sum / (x.Length / 4 * 3.0);
    }
    private static byte[] Decode(string path, out int width, out int height)
    {
        var bytes = File.ReadAllBytes(path);
        var idat = new MemoryStream();
        width = height = 0;
        for (var p = 8; p < bytes.Length;)
        {
            var length = (bytes[p] << 24) | (bytes[p + 1] << 16) | (bytes[p + 2] << 8) | bytes[p + 3];
            var type = System.Text.Encoding.ASCII.GetString(bytes, p + 4, 4);
            if (type == "IHDR") { width = (bytes[p + 8] << 24) | (bytes[p + 9] << 16) | (bytes[p + 10] << 8) | bytes[p + 11]; height = (bytes[p + 12] << 24) | (bytes[p + 13] << 16) | (bytes[p + 14] << 8) | bytes[p + 15]; }
            if (type == "IDAT") idat.Write(bytes, p + 8, length);
            p += 12 + length;
        }
        idat.Position = 0;
        var raw = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionMode.Decompress)) z.CopyTo(raw);
        var data = raw.ToArray();
        var pixels = new byte[width * height * 4];
        for (var row = 0; row < height; row++) Buffer.BlockCopy(data, row * (width * 4 + 1) + 1, pixels, row * width * 4, width * 4);
        return pixels;
    }
}
'@
}
