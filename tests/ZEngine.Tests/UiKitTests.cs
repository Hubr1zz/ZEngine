using System.Numerics;
using System.Reflection;
using System.Text;
using ZEngine.Core;
using ZEngine.Tools;
using ZEngine.Tools.Kit;

namespace ZEngine.Tests;

/// <summary>The parts of the UI kit that work without a window: theme file, texts, curves, the rows of the tuning panel.</summary>
public sealed class UiKitTests : IDisposable
{
    private static readonly string[] _textColors = ["color.text.primary", "color.text.secondary", "color.text.muted", "color.accent", "color.success", "color.warning", "color.error", "color.tuned", "color.ai"];

    private readonly string _folder = Directory.CreateTempSubdirectory("zengine-ui-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static string ThemeText => File.ReadAllText(Path.Combine(TestRepo.Root, "src/ZEngine.Core/Theme/editor.theme"));

    [Fact]
    public void ThemeTextColorsAreReadableOnEverySurface()
    {
        Assert.True(UiTheme.TryParse(ThemeText, out var theme, out var error), error);
        foreach (var key in _textColors)
        {
            var contrast = theme.LowestContrast(theme.Colors.Single(color => color.Key == key).Color);
            Assert.True(contrast >= UiTheme.MinTextContrast, $"{key}: {contrast:0.00}");
        }
        // The text on a filled accent button.
        Assert.True(UiTheme.Contrast(theme.Accent, theme.Sunken) >= UiTheme.MinTextContrast);
    }

    [Fact]
    public void ThemeSpacingIsOnTheFourPointGrid()
    {
        var theme = UiTheme.Default;
        Assert.All(new[] { theme.SpaceXs, theme.SpaceSm, theme.SpaceMd, theme.SpaceLg, theme.SpaceXl }, space => Assert.Equal(0f, space % 4f));
    }

    [Fact]
    public void ContrastFollowsWcag()
    {
        Assert.Equal(21f, UiTheme.Contrast(Vector4.One, Vector4.UnitW), 2);
        Assert.Equal(1f, UiTheme.Contrast(Vector4.One, Vector4.One), 3);
        var grey = new Vector4(0x77 / 255f, 0x77 / 255f, 0x77 / 255f, 1f);
        Assert.Equal(4.48f, UiTheme.Contrast(Vector4.One, grey), 2);
    }

    [Theory]
    [InlineData("color.accent = ", "color.accent = purple", "color.accent")]
    [InlineData("color.accent = ", "color.acent = 74a5de", "color.acent")]
    [InlineData("font.body = ", "font.body = big", "font.body")]
    [InlineData("font.body = ", "font.body = 400", "font.body")]
    [InlineData("space.md = ", "", "space.md")]
    public void BrokenThemeLineIsNamed(string start, string replacement, string named)
    {
        var lines = ThemeText.Split('\n');
        var index = Array.FindIndex(lines, line => line.StartsWith(start, StringComparison.Ordinal));
        Assert.True(index >= 0, $"no line '{start}'");
        lines[index] = replacement;
        Assert.False(UiTheme.TryParse(string.Join('\n', lines), out _, out var error));
        Assert.Contains(named, error, StringComparison.Ordinal);
    }

    [Fact]
    public void ThemeWatcherKeepsTheErrorUntilTheFileIsGoodAgain()
    {
        var path = Path.Combine(_folder, "editor.theme");
        File.WriteAllText(path, ThemeText);
        var watcher = new ThemeWatcher(path);
        Assert.True(watcher.Poll(1, out var theme));
        Assert.NotNull(theme);
        Assert.False(watcher.Poll(1, out _));

        File.WriteAllText(path, "color.accent = x");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(1));
        Assert.True(watcher.Poll(1, out theme));
        Assert.Null(theme);
        Assert.NotEmpty(watcher.Error);

        File.WriteAllText(path, ThemeText);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
        Assert.True(watcher.Poll(1, out theme));
        Assert.NotNull(theme);
        Assert.Empty(watcher.Error);

        File.Delete(path);
        Assert.True(watcher.Poll(1, out theme));
        Assert.Null(theme);
        Assert.NotEmpty(watcher.Error);
        Assert.False(watcher.Poll(1, out _));
    }

    [Fact]
    public void TextsKeepTheirContentWhenMixedAndGrown()
    {
        UiText first = $"一{1}";
        UiText second = $"二{2.5f:0.00}";
        first.AppendLiteral("！");
        UiText nested = $"[{first}|{second}]";
        Assert.Equal("一1！", Encoding.UTF8.GetString(first.Utf8));
        Assert.Equal("二2.50", Encoding.UTF8.GetString(second.Utf8));
        Assert.Equal("[一1！|二2.50]", Encoding.UTF8.GetString(nested.Utf8));
        UiText large = new string('长', 100_000);
        Assert.Equal(300_000, large.Length);
        Assert.Equal("一1！", Encoding.UTF8.GetString(first.Utf8));
        UiText.NextFrame();
    }

    [Fact]
    public void TextsDoNotAllocateOnceWarm()
    {
        for (var i = 0; i < 200; i++)
            Format(i);
        Assert.Equal(0.0, ManagedAllocation.PerFrame(100, Format));

        static void Format(int i)
        {
            UiText.NextFrame();
            UiText text = $"雨强 {0.34f:0.00}，第 {i} 帧";
            Assert.False(text.IsEmpty);
        }
    }

    [Theory]
    [InlineData("短", "短")]
    [InlineData("一二三四", "一二")] // 8 bytes hold two characters and the 0, not half of the third
    [InlineData("", "")]
    public void TypedTextIsCutAtWholeCharacters(string text, string expected)
    {
        var buffer = new byte[8];
        Ui.Fill(buffer, text);
        Assert.Equal(expected, Ui.Decode(buffer));
    }

    [Fact]
    public void CurveIsLinearBetweenPointsAndConstantOutside()
    {
        List<Vector2> points = [new(0.2f, 0.5f), new(0.6f, 1f)];
        Assert.Equal(0.5f, UiCurve.Evaluate(points, 0f));
        Assert.Equal(0.75f, UiCurve.Evaluate(points, 0.4f), 4);
        Assert.Equal(1f, UiCurve.Evaluate(points, 1f));
        Assert.Equal(0f, UiCurve.Evaluate([], 0.5f));
    }

    [Fact]
    public void CurvePointsStayInOrderAndInRange()
    {
        List<Vector2> points = [new(0f, 0f), new(1f, 1f)];
        Assert.Equal(1, UiCurve.Insert(points, new Vector2(0.5f, 0.5f)));
        Assert.True(UiCurve.Move(points, 1, new Vector2(3f, 3f)));
        Assert.True(points[1].X < 1f);
        Assert.Equal(1f, points[1].Y);
        Assert.True(UiCurve.Move(points, 0, new Vector2(-1f, 0.2f)));
        Assert.Equal(new Vector2(0f, 0.2f), points[0]);
        Assert.False(UiCurve.Move(points, 0, new Vector2(-1f, 0.2f)));
    }

    [Fact]
    public void DiscardDropsOneEditAndAppliesTheFileValue()
    {
        var path = Write("fog.density = 0.02\nfog.max = 0.9\n");
        ParamFile? applied = null;
        var source = new TuningSource(path, values => applied = values);
        source.SetValue("fog.density", "0.5");
        source.SetValue("fog.max", "0.1");
        source.Discard("fog.density");
        Assert.False(source.IsEdited("fog.density"));
        Assert.True(source.IsEdited("fog.max"));
        Assert.Equal(0.02f, applied!.GetFloat("fog.density", -1f));
        Assert.Equal(0.1f, applied.GetFloat("fog.max", -1f));
        Assert.Equal("fog.density = 0.02\nfog.max = 0.9\n", File.ReadAllText(path));
    }

    [Fact]
    public void TuningViewFollowsEditsAndSearch()
    {
        var source = new TuningSource(Write("light.ambient = 0.1 0.2 0.3 @tuned\nlight.exposure = 1\nfog.dir = 1 0 0\nscene.name = yard\n"), _ => { });
        var view = new TuningView(source);
        view.Refresh("");
        Assert.Equal(["light", "fog", "scene"], view.Groups.Select(group => group.Name));
        Assert.Equal([TuningKind.Color, TuningKind.Number], view.Groups[0].Rows.Select(row => row.Kind));
        Assert.Equal(TuningKind.Vector, view.Groups[1].Rows[0].Kind);
        Assert.Equal(TuningKind.Text, view.Groups[2].Rows[0].Kind);
        Assert.Equal(UiMark.Tuned, view.Groups[0].Rows[0].Field.Mark);

        var rows = view.Groups[0];
        view.Refresh("");
        Assert.Same(rows, view.Groups[0]);

        source.SetValue("light.exposure", "2");
        view.Refresh("");
        Assert.Equal(1, view.Groups[0].Edited);
        Assert.Equal((2f, 1f), (view.Groups[0].Rows[1].Numbers.X, view.Groups[0].Rows[1].FileNumbers.X));

        view.Refresh("FOG");
        Assert.Equal("fog", Assert.Single(view.Groups).Name);
    }

    /// <summary>Extension authors build panels from the kit only: no public signature of the tool layer may need ImGui.</summary>
    [Fact]
    public void PublicToolApiShowsNoImGuiType()
    {
        const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var leaks = new List<string>();
        foreach (var type in typeof(Ui).Assembly.GetExportedTypes())
        {
            Check(type, type.BaseType);
            foreach (var member in type.GetInterfaces())
                Check(type, member);
            foreach (var method in type.GetMethods(Declared).Where(method => method.IsPublic || method.IsFamily))
            {
                Check(method, method.ReturnType);
                foreach (var parameter in method.GetParameters())
                    Check(method, parameter.ParameterType);
            }
            foreach (var constructor in type.GetConstructors(Declared).Where(constructor => constructor.IsPublic || constructor.IsFamily))
            {
                foreach (var parameter in constructor.GetParameters())
                    Check(constructor, parameter.ParameterType);
            }
            foreach (var field in type.GetFields(Declared).Where(field => field.IsPublic || field.IsFamily))
                Check(field, field.FieldType);
        }
        Assert.Empty(leaks);

        void Check(MemberInfo member, Type? used)
        {
            if (used == null)
                return;
            if (used.HasElementType)
                Check(member, used.GetElementType());
            if (used.IsGenericType)
                Array.ForEach(used.GetGenericArguments(), argument => Check(member, argument));
            if (used.Namespace?.StartsWith("Hexa.", StringComparison.Ordinal) == true)
                leaks.Add($"{member.DeclaringType?.Name}.{member.Name}: {used}");
        }
    }

    private string Write(string text)
    {
        var path = Path.Combine(_folder, "values.params");
        File.WriteAllText(path, text);
        return path;
    }
}
