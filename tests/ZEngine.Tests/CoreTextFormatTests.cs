using System.Text;
using ZEngine.Core;

namespace ZEngine.Tests;

public sealed class CoreTextFormatTests
{
    [Fact]
    public void ParamWriterSortsKeysOrdinallyWithLfEndings()
    {
        var writer = new ParamWriter();
        writer.Set("b.z", 1L);
        writer.Set("a.b", "text");
        writer.Set("B.a", 2L);
        Assert.Equal("B.a = 2\na.b = text\nb.z = 1\n", writer.ToString());
    }

    [Fact]
    public void ParamWriterRejectsInvalidKeysValuesAndDuplicates()
    {
        foreach (var key in new[] { "", "a b", "a=b", "a#b" })
            Assert.Throws<ArgumentException>(() => new ParamWriter().Set(key, "v"));
        foreach (var value in new[] { "", " x", "x ", "a#b", "a\nb" })
            Assert.Throws<ArgumentException>(() => new ParamWriter().Set("k", value));

        var writer = new ParamWriter();
        writer.Set("dup", 1L);
        Assert.Throws<ArgumentException>(() => writer.Set("dup", 2L));
    }

    [Fact]
    public void FloatsRoundTripBitExact()
    {
        float[] values = [0f, float.NegativeZero, 1f / 3f, 1e-7f, 123456.789f, float.Epsilon, float.MaxValue, -2.5f, 0.1f];
        foreach (var value in values)
        {
            var writer = new ParamWriter();
            writer.Set("v", value);
            Assert.True(ParamFile.TryParse(writer.ToString(), out var file, out var error), error);
            var read = new ParamReader(file).GetFloat("v");
            Assert.Equal(BitConverter.SingleToInt32Bits(value), BitConverter.SingleToInt32Bits(read));
        }
    }

    [Fact]
    public void ParamReaderReadsTypesAndRejectsUnreadKeys()
    {
        const string text = "p.i = -5\np.u = 0x00000000000000FF\np.d = 42\np.f = 1.5\np.s = hello\nother = 1\n";
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);

        var reader = new ParamReader(file, "p.");
        Assert.Equal(-5L, reader.GetInt64("i"));
        Assert.Equal(255UL, reader.GetUInt64("u"));
        Assert.Equal(42UL, reader.GetUInt64("d"));
        Assert.Equal(1.5f, reader.GetFloat("f"));
        Assert.Equal("hello", reader.GetString("s"));
        Assert.True(reader.Has("i"));
        Assert.False(reader.Has("missing"));
        Assert.Equal(new[] { "d", "f", "i", "s", "u" }, reader.Keys.ToArray());
        reader.EnsureAllRead();

        var partial = new ParamReader(file, "p.");
        Assert.Equal(-5L, partial.GetInt64("i"));
        var unread = Assert.Throws<FormatException>(partial.EnsureAllRead);
        Assert.Contains("p.d", unread.Message);

        var missing = Assert.Throws<FormatException>(() => reader.GetString("missing"));
        Assert.Contains("p.missing", missing.Message);
        Assert.Throws<FormatException>(() => reader.GetInt32("s"));
    }

    [Fact]
    public void Fnv1a64MatchesReferenceVectors()
    {
        Assert.Equal(0xCBF29CE484222325UL, Fnv1a64.Hash(""));
        Assert.Equal(0xAF63DC4C8601EC8CUL, Fnv1a64.Hash("a"));
        Assert.Equal(0x85944171F73967E8UL, Fnv1a64.Hash("foobar"));
        Assert.Equal(Fnv1a64.Hash("foobar"), Fnv1a64.Hash(Encoding.UTF8.GetBytes("bar"), Fnv1a64.Hash("foo")));
    }
}
