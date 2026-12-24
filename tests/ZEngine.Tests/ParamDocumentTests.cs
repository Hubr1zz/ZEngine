using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Tests;

public sealed class ParamDocumentTests
{
    [Fact]
    public void ParamFileParsesTunedMarkers()
    {
        const string text = "a = 1 @tuned\nb = 1 2 3 @tuned # c\nc = x@tuned\nd = 4\n";
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        Assert.True(file.IsTuned("a"));
        Assert.True(file.IsTuned("b"));
        Assert.False(file.IsTuned("c"));
        Assert.False(file.IsTuned("d"));
        Assert.True(file.TryGetFloat("a", out var a));
        Assert.Equal(1f, a);
        Assert.True(file.TryGetVec3("b", out var b));
        Assert.Equal(new Vector3(1f, 2f, 3f), b);
        Assert.True(file.TryGetString("c", out var c));
        Assert.Equal("x@tuned", c);
        Assert.Equal(2, file.TunedKeys.Count);
    }

    [Fact]
    public void MarkerWithoutValueIsRejected()
    {
        Assert.False(ParamFile.TryParse("e = @tuned", out _, out var error));
        Assert.Contains("missing value", error);
    }

    [Theory]
    [InlineData("# header\nfog.density = 0.02   # thick\n\nlight.exposure = 1\n")]
    [InlineData("a = 1\r\n# c\r\n\r\nb = 2 3 4")]
    [InlineData("a = 1 @tuned\nb = 1 2 3 @tuned   # note\nc = 2\n")]
    public void ParseKeepsTextByteIdentical(string text)
    {
        Assert.Equal(text, ParamDocument.Parse(text).Text);
    }

    [Fact]
    public void SetChangesOnlyThatLine()
    {
        const string text = "# header\r\nfog.density = 0.02\r\nlight.exposure = 1   # sun\r\n\r\nlight.ambient = 0.1 0.2 0.3\r\n";
        var document = ParamDocument.Parse(text);
        document.Set("light.exposure", "0.01", true);
        var oldLines = text.Split('\n');
        var newLines = document.Text.Split('\n');
        Assert.Equal(oldLines.Length, newLines.Length);
        for (var i = 0; i < oldLines.Length; i++)
        {
            var expected = oldLines[i].StartsWith("light.exposure") ? "light.exposure = 0.01 @tuned   # sun\r" : oldLines[i];
            Assert.Equal(expected, newLines[i]);
        }
    }

    [Fact]
    public void SetKeepsLineEndingWithoutComment()
    {
        var document = ParamDocument.Parse("a = 1\r\nlight.exposure = 5\r\nb = 2\r\n");
        document.Set("light.exposure", "0.01", true);
        Assert.Equal("a = 1\r\nlight.exposure = 0.01 @tuned\r\nb = 2\r\n", document.Text);
    }

    [Fact]
    public void SetKeepsComment()
    {
        var document = ParamDocument.Parse("fog.density = 0.02   # thick");
        document.Set("fog.density", "0.03", true);
        Assert.Equal("fog.density = 0.03 @tuned   # thick", document.Text);
    }

    [Fact]
    public void SetCanUntag()
    {
        var document = ParamDocument.Parse("x = 5 @tuned # keep");
        document.Set("x", "5", false);
        Assert.Equal("x = 5 # keep", document.Text);
        Assert.True(document.TryGet("x", out var entry));
        Assert.False(entry.Tuned);
        Assert.Equal("5", entry.Value);
    }

    [Fact]
    public void SetWithSameValueAndTagIsNoOp()
    {
        const string text = "a   =   1 @tuned   # c\r\nb = 2\r\n";
        var document = ParamDocument.Parse(text);
        document.Set("a", "1", true);
        document.Set("b", "2", false);
        Assert.Equal(text, document.Text);
    }

    [Fact]
    public void SetRejectsMissingKeyAndInvalidValues()
    {
        var document = ParamDocument.Parse("a = 1\n");
        Assert.Throws<KeyNotFoundException>(() => document.Set("missing", "1", false));
        foreach (var value in new[] { "", " 1", "1 ", "a # b", "1 @tuned", "@tuned", "a\nb", "a\rb" })
            Assert.Throws<ArgumentException>(() => document.Set("a", value, false));
        Assert.Equal("a = 1\n", document.Text);
    }

    [Fact]
    public void IsValidValueAcceptsPlainValues()
    {
        Assert.True(ParamDocument.IsValidValue("1 2 3"));
        Assert.True(ParamDocument.IsValidValue("x@tuned"));
        Assert.False(ParamDocument.IsValidValue("@tuned"));
    }

    [Fact]
    public void ToParamFileReflectsEdits()
    {
        var document = ParamDocument.Parse("a = 1\nb = 2 @tuned\n");
        document.Set("a", "7", true);
        document.Set("b", "3", false);
        var file = document.ToParamFile();
        Assert.Equal(7f, file.GetFloat("a", 0f));
        Assert.Equal(3f, file.GetFloat("b", 0f));
        Assert.True(file.IsTuned("a"));
        Assert.False(file.IsTuned("b"));
        Assert.Equal(2, file.Keys.Count);
    }

    [Fact]
    public void EntriesListKeysInFileOrderWithLineNumbers()
    {
        var document = ParamDocument.Parse("# c\nb = 1\n\na = 2 @tuned\n");
        Assert.Equal(new[] { new ParamEntry("b", "1", false, 2), new ParamEntry("a", "2", true, 4) }, document.Entries);
    }

    [Fact]
    public void DuplicateKeyFails()
    {
        Assert.False(ParamDocument.TryParse("a = 1\na = 2", out _, out var error));
        Assert.Contains("duplicate key", error);
        Assert.Throws<FormatException>(() => ParamDocument.Parse("a = 1\na = 2"));
    }

    [Theory]
    [InlineData("a.x = 1\nb.y = 2\n", "a.z", "a.x = 1\na.z = 5\nb.y = 2\n")]
    [InlineData("a.x = 1\n# end\n", "c.z", "a.x = 1\n# end\nc.z = 5\n")]
    [InlineData("a.x = 1\r\nb.y = 2", "b.z", "a.x = 1\r\nb.y = 2\r\nb.z = 5")]
    [InlineData("a.x = 1\r\nb.y = 2\r\n", "b.z", "a.x = 1\r\nb.y = 2\r\nb.z = 5\r\n")]
    [InlineData("", "a", "a = 5\n")]
    public void AddPutsAKeyAfterItsGroupAndRemoveTakesItOutAgain(string text, string key, string expected)
    {
        var document = ParamDocument.Parse(text);
        document.Add(key, "5", false);
        Assert.Equal(expected, document.Text);
        Assert.True(document.TryGet(key, out var entry));
        Assert.Equal("5", entry.Value);
        document.Set(key, "6", true);
        Assert.Equal(expected.Replace("= 5", "= 6 @tuned"), document.Text);
        Assert.True(document.Remove(key));
        Assert.False(document.Remove(key));
        Assert.Equal(ParamDocument.Parse(text).Entries.Select(e => (e.Key, e.Value)), document.Entries.Select(e => (e.Key, e.Value)));
    }

    [Theory]
    [InlineData("a.x", "1")]
    [InlineData("a b", "1")]
    [InlineData("a.y", "1 # c")]
    public void AddRefusesWhatWouldNotBeOneNewKey(string key, string value) => Assert.ThrowsAny<ArgumentException>(() => ParamDocument.Parse("a.x = 1\n").Add(key, value, false));
}
