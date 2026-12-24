using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using ZEngine.Analyzers;

namespace ZEngine.Tests;

/// <summary><see cref="StateGenerator"/> and the rules ZE0040 to ZE0047 of <see cref="StateAnalyzer"/>.</summary>
public sealed class StateGeneratorTests
{
    // One member of every kind and every option, in a class (members assigned), a record (init-only) and a struct.
    private const string EveryKind = """
        using System.Collections.Generic;
        using System.Collections.Immutable;
        using System.Numerics;
        using ZEngine.Core;

        namespace Probe.Game;

        public enum Mood
        {
            Calm,
            VeryAngry,
        }

        public readonly record struct Tag(int Number)
        {
            public override string ToString() => "t" + Number;

            public static bool TryParse(string text, out Tag tag)
            {
                tag = default;
                if (text.Length < 2 || text[0] != 't' || !int.TryParse(text.Substring(1), out var number))
                    return false;
                tag = new Tag(number);
                return true;
            }
        }

        [State]
        public partial struct Step
        {
            [StateField("at")] public Vector3 At;
            [StateField("ticks")] public long Ticks;
        }

        [State]
        public sealed partial record Rates
        {
            [StateField("rates.fast")] public float Fast { get; init; } = 1f;
            [StateField("rates.mood")] public Mood Mood { get; init; }
        }

        [State]
        public sealed partial class Extra
        {
            [StateField("note")] public string Note = "none";
        }

        [State]
        public sealed partial class Everything
        {
            public const int PairCount = 2;

            [StateField("on")] public bool On;
            [StateField("small")] public byte Small;
            [StateField("short")] public short Short;
            [StateField("count")] public int Count { get; private set; }
            [StateField("wide")] public uint Wide;
            [StateField("big")] public long Big;
            [StateField("seed")] public ulong Seed;
            [StateField("speed")] public float Speed;
            [StateField("name")] public string Name = "";
            [StateField("mood")] public Mood Mood;
            [StateField("tag")] public Tag Tag;
            [StateField("v2")] public Vector2 V2;
            [StateField("v3")] public Vector3 V3;
            [StateField("v4")] public Vector4 V4;
            [StateField("turn")] public Quaternion Turn;
            [StateField("first")] public Step First;
            [StateField] public Rates Rates = new();
            [StateField("numbers")] public int[] Numbers = [];
            [StateField("steps", CountKey = "step_total", MaxCount = 4)] public List<Step> Steps = [];
            [StateField("tags")] public ImmutableArray<Tag> Tags = [];
            [StateField("pair", Length = nameof(PairCount))] public float[] Pair = new float[PairCount];
            [StateField("has_extra")] public bool HasExtra;
            [StateField("extra", When = nameof(HasExtra))] public Extra? Extra;
            [StateByHand("nowhere: the probe leaves it out")] public int ByHand;
            [NotState("scratch")] public int Scratch;

            [NotState("counts the calls of the hook")]
            public int Loads { get; private set; }

            public void SetCount(int count) => Count = count;

            partial void OnStateRead(ParamReader reader, string prefix) => Loads++;
        }

        public static class Driver
        {
            public static string Write(bool withExtra)
            {
                var all = new Everything
                {
                    On = true, Small = 200, Short = -3, Wide = 4000000000, Big = -5000000000, Seed = ulong.MaxValue, Speed = 0.1f, Name = "weather.rain", Mood = Mood.VeryAngry,
                    Tag = new Tag(7), V2 = new Vector2(1f, 2f), V3 = new Vector3(3f, 4f, 5f), V4 = new Vector4(6f, 7f, 8f, 9f), Turn = Quaternion.Identity,
                    First = new Step { At = Vector3.UnitY, Ticks = 11 }, Rates = new Rates { Fast = 2.5f, Mood = Mood.Calm }, Numbers = [3, 1, 2],
                    Steps = [new Step { At = Vector3.UnitX, Ticks = 1 }, new Step { Ticks = 2 }], Tags = [new Tag(1), new Tag(22)], Pair = [0.5f, -0.5f],
                    HasExtra = withExtra, Extra = withExtra ? new Extra { Note = "kept" } : null, ByHand = 1, Scratch = 2,
                };
                all.SetCount(42);
                return Text(all);
            }

            public static string Copy(string text)
            {
                if (!ParamFile.TryParse(text, out var file, out var error))
                    throw new System.FormatException(error);
                var reader = new ParamReader(file);
                var all = Everything.ReadState(reader, "p.");
                reader.EnsureAllRead();
                if (all.Loads != 1)
                    throw new System.InvalidOperationException("the hook was not called once");
                var again = new Everything();
                again.LoadState(new ParamReader(file), "p.");
                return Text(all) + "---\n" + Text(again);
            }

            private static string Text(Everything all)
            {
                var writer = new ParamWriter();
                all.WriteState(writer, "p.");
                return writer.ToString();
            }
        }
        """;

    private const string Expected = """
        p.big = -5000000000
        p.count = 42
        p.extra.note = kept
        p.first.at.x = 0
        p.first.at.y = 1
        p.first.at.z = 0
        p.first.ticks = 11
        p.has_extra = 1
        p.mood = very_angry
        p.name = weather.rain
        p.numbers.0 = 3
        p.numbers.1 = 1
        p.numbers.2 = 2
        p.numbers_count = 3
        p.on = 1
        p.pair.0 = 0.5
        p.pair.1 = -0.5
        p.rates.fast = 2.5
        p.rates.mood = calm
        p.seed = 18446744073709551615
        p.short = -3
        p.small = 200
        p.speed = 0.1
        p.step_total = 2
        p.steps.0.at.x = 1
        p.steps.0.at.y = 0
        p.steps.0.at.z = 0
        p.steps.0.ticks = 1
        p.steps.1.at.x = 0
        p.steps.1.at.y = 0
        p.steps.1.at.z = 0
        p.steps.1.ticks = 2
        p.tag = t7
        p.tags.0 = t1
        p.tags.1 = t22
        p.tags_count = 2
        p.turn.w = 1
        p.turn.x = 0
        p.turn.y = 0
        p.turn.z = 0
        p.v2.x = 1
        p.v2.y = 2
        p.v3.x = 3
        p.v3.y = 4
        p.v3.z = 5
        p.v4.w = 9
        p.v4.x = 6
        p.v4.y = 7
        p.v4.z = 8
        p.wide = 4000000000

        """;

    [Fact]
    public void EveryKindOfMemberIsWrittenAndReadBack()
    {
        var driver = Load(EveryKind);
        var text = Call(driver, "Write", true);
        Assert.Equal(Expected.ReplaceLineEndings("\n"), text);
        Assert.Equal(text + "---\n" + text, Call(driver, "Copy", text));

        // A member whose condition is false is neither written nor expected.
        var without = Call(driver, "Write", false);
        Assert.Equal(Expected.ReplaceLineEndings("\n").Replace("p.extra.note = kept\n", "").Replace("p.has_extra = 1", "p.has_extra = 0"), without);
        Assert.Equal(without + "---\n" + without, Call(driver, "Copy", without));
    }

    [Theory]
    [InlineData("p.on = 1", "p.on = 2", "key 'p.on' must be 0 or 1")]
    [InlineData("p.small = 200", "p.small = 256", "key 'p.small' must be 0..255")]
    [InlineData("p.speed = 0.1", "p.speed = NaN", "p.speed must be finite")]
    [InlineData("p.v3.y = 4", "p.v3.y = Infinity", "p.v3.y must be finite")]
    [InlineData("p.mood = very_angry", "p.mood = VeryAngry", "key 'p.mood' must be one of calm, very_angry")]
    [InlineData("p.tag = t7", "p.tag = 7", "key 'p.tag' must be a Tag")]
    [InlineData("p.step_total = 2", "p.step_total = 5", "key 'p.step_total' must be 0..4")]
    [InlineData("p.numbers_count = 3", "p.numbers_count = -1", "key 'p.numbers_count' must be 0..65536")]
    [InlineData("p.numbers_count = 3", "p.numbers_count = 2", "unknown key 'p.numbers.2'")]
    [InlineData("p.pair.1 = -0.5\n", "", "missing key 'p.pair.1'")]
    [InlineData("p.has_extra = 1", "p.has_extra = 0", "unknown key 'p.extra.note'")]
    public void DamagedTextIsRejected(string from, string to, string expected)
    {
        var driver = Load(EveryKind);
        var text = Call(driver, "Write", true);
        Assert.Contains(from, text);
        var error = Assert.Throws<TargetInvocationException>(() => Call(driver, "Copy", text.Replace(from, to)));
        Assert.Equal(expected, Assert.IsType<FormatException>(error.InnerException).Message);
    }

    /// <summary>The output is compared as text, so an accidental change of the generated code shows up in review.</summary>
    [Fact]
    public void GeneratedCodeIsStable()
    {
        var (generated, _) = Generate("""
            using System.Collections.Generic;
            using System.Numerics;
            using ZEngine.Core;

            namespace Probe.Game;

            #pragma warning disable CS0169, CS0414, CS0649

            public enum Mood
            {
                Calm,
                VeryAngry,
            }

            public sealed partial class Herd
            {
                [State]
                private partial struct Animal
                {
                    [StateField("at")] public Vector3 At;
                    [StateField("mood")] public Mood Mood;
                }

                [State]
                internal sealed partial record Rules
                {
                    [StateField("rules.speed")] public float Speed { get; init; }
                }

                [State]
                public sealed partial class Pen
                {
                    [StateField("open")] private bool _open;
                    [StateField("animal", CountKey = "animals", MaxCount = 8)] private List<Animal> _animals = [];
                    [StateField("has_rules")] private bool _hasRules;
                    [StateField(When = nameof(_hasRules))] private Rules? _rules;
                    [NotState("derived from the animals")] private int _calm;
                }
            }
            """);
        var path = Path.Combine(TestRepo.Root, "tests", "ZEngine.Tests", "Snapshots", "state_generator.txt");
        if (Environment.GetEnvironmentVariable("ZENGINE_UPDATE_SNAPSHOTS") == "1")
            File.WriteAllText(path, generated);
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), generated);
    }

    /// <summary>A generic container writes and reads any generated type through <c>IStateText</c>.</summary>
    [Fact]
    public void GenericCodeCanWriteAndReadGeneratedTypes()
    {
        var driver = Load("""
            using ZEngine.Core;

            namespace Probe.Game;

            [State]
            internal partial struct Coin
            {
                [StateField("worth")] public int Worth;
            }

            public static class Driver
            {
                public static string Copy(string text)
                {
                    ParamFile.TryParse(text, out var file, out _);
                    var writer = new ParamWriter();
                    Write(Read<Coin>(new ParamReader(file!)), writer);
                    return writer.ToString();
                }

                private static T Read<T>(ParamReader reader) where T : IStateText<T> => T.ReadState(reader, "p.");

                private static void Write<T>(T value, ParamWriter writer) where T : IStateText<T> => value.WriteState(writer, "p.");
            }
            """);
        Assert.Equal("p.worth = 3\n", Call(driver, "Copy", "p.worth = 3\n"));
    }

    [Theory]
    [InlineData("public struct Plain { public int X; }")]
    [InlineData("[State] public sealed class ByHand { [StateByHand(\"Write\")] private int _x; [NotState(\"scratch\")] private int _y; }")]
    public void ATypeWithoutStateFieldsGetsNothing(string source) => Assert.Equal("", Generate("using ZEngine.Core;\nnamespace Probe;\n#pragma warning disable CS0169\n" + source).Text);

    [Theory]
    [InlineData("[State] public class A { [StateField(\"x\")] public int X; }", StateAnalyzer.TypeId)]
    [InlineData("public class Outer { [State] public partial class A { [StateField(\"x\")] public int X; } }", StateAnalyzer.TypeId)]
    [InlineData("[State] public partial class A<T> { [StateField(\"x\")] public int X; }", StateAnalyzer.TypeId)]
    [InlineData("public class B { public int Hidden; } [State] public partial class A : B { [StateField(\"x\")] public int X; }", StateAnalyzer.TypeId)]
    [InlineData("[State] public partial class A(int y) { [StateField(\"x\")] public int X = y; }", StateAnalyzer.TypeId)]
    [InlineData("[State] public partial record A([property: StateField(\"x\")] int X);", StateAnalyzer.TypeId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public int X; public int Forgotten; }", StateAnalyzer.UnclassifiedId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public int X; public int Forgotten { get; set; } }", StateAnalyzer.UnclassifiedId)]
    [InlineData("[State] public class A { [StateByHand(\"Write\")] public int X; private int _forgotten; }", StateAnalyzer.UnclassifiedId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public double X; }", StateAnalyzer.MemberTypeId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public int[][] X = []; }", StateAnalyzer.MemberTypeId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public System.Collections.Generic.Dictionary<int, int> X = []; }", StateAnalyzer.MemberTypeId)]
    [InlineData("[System.Flags] public enum F { A = 1, B = 2 } [State] public partial class A { [StateField(\"x\")] public F X; }", StateAnalyzer.MemberTypeId)]
    [InlineData("public enum E { A, B = A } [State] public partial class A { [StateField(\"x\")] public E X; }", StateAnalyzer.MemberTypeId)]
    [InlineData("[State] public partial class N { public N(int a) { } [StateField(\"y\")] public int Y; } [State] public partial class A { [StateField(\"n\")] public N N = new(1); }", StateAnalyzer.MemberTypeId)]
    [InlineData("[State] public class N { [StateByHand(\"Write\")] public int Y; } [State] public partial class A { [StateField(\"n\")] public N N = new(); }", StateAnalyzer.MemberTypeId)]
    [InlineData("[State] public partial class A { [StateField(\"X\")] public int X; }", StateAnalyzer.KeyId)]
    [InlineData("[State] public partial class A { [StateField(\"a..b\")] public int X; }", StateAnalyzer.KeyId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public int X; [StateField(\"x\")] public int Y; }", StateAnalyzer.KeyId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public int[] X = []; [StateField(\"x_count\")] public int Y; }", StateAnalyzer.KeyId)]
    [InlineData("[State] public partial class A { [StateField(\"x\", CountKey = \"N\")] public int[] X = []; }", StateAnalyzer.KeyId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public readonly int X; }", StateAnalyzer.AssignId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public int X { get; } }", StateAnalyzer.AssignId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public int X; [NotState(\" \")] public int Y; }", StateAnalyzer.OptionId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public int X; [StateByHand(\"\")] public int Y; }", StateAnalyzer.OptionId)]
    [InlineData("[State] public partial class A { [StateField(\"x\"), NotState(\"both\")] public int X; }", StateAnalyzer.OptionId)]
    [InlineData("[State] public partial class A { [StateField] public int X; }", StateAnalyzer.OptionId)]
    [InlineData("[State] public partial class A { [StateField(\"x\", CountKey = \"n\")] public int X; }", StateAnalyzer.OptionId)]
    [InlineData("[State] public partial class A { [StateField(\"x\", MaxCount = 3)] public int X; }", StateAnalyzer.OptionId)]
    [InlineData("[State] public partial class A { public const int N = 2; [StateField(\"x\", CountKey = \"n\", Length = nameof(N))] public int[] X = []; }", StateAnalyzer.OptionId)]
    [InlineData("[State] public partial class A { [StateField(\"x\", Length = \"Missing\")] public int[] X = []; }", StateAnalyzer.OptionId)]
    [InlineData("[State] public partial class A { [StateField(\"x\", When = \"Missing\")] public int X; }", StateAnalyzer.OptionId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public string? X; }", StateAnalyzer.OptionId)]
    [InlineData("[State] public partial class A { [StateField(\"on\")] public bool On { get; init; } [StateField(\"x\", When = nameof(On))] public int X { get; init; } }", StateAnalyzer.OptionId)]
    [InlineData("[State] public partial class A { [StateField(\"x\", When = nameof(On))] public int X; [StateField(\"on\")] public bool On; }", StateAnalyzer.OptionId)]
    [InlineData("[State] public partial class A { [StateField(\"x\", Length = nameof(N))] public int[] X = []; [StateField(\"n\")] public int N; }", StateAnalyzer.OptionId)]
    [InlineData("public class A { [StateField(\"x\")] public int X; }", StateAnalyzer.MisplacedId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public int X; [NotState(\"static\")] public static int Y; }", StateAnalyzer.MisplacedId)]
    [InlineData("[State] public partial class A { [StateField(\"x\")] public int X; [NotState(\"computed\")] public int Y => X; }", StateAnalyzer.MisplacedId)]
    [InlineData("public sealed class M : ZEngine.Simulation.IWorldModule { public string Id => \"m\"; public void Step(ZEngine.Simulation.World world, ZEngine.Simulation.InputFrame input) { } public void Write(ParamWriter writer) { } }", StateAnalyzer.ModuleId)]
    public async Task ProblemsAreReported(string source, string expected)
    {
        var diagnostics = await Analyze("using ZEngine.Core;\nnamespace Probe;\n" + source);
        Assert.Equal([expected], diagnostics.Select(diagnostic => diagnostic.Id).Distinct());
        Assert.All(diagnostics, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
    }

    [Theory]
    [InlineData(EveryKind)]
    [InlineData("using ZEngine.Core; [State] public sealed class Generic<T> { [StateByHand(\"Write\")] private T[] _x = []; }")]
    [InlineData("using ZEngine.Core; [State] public sealed class M : ZEngine.Simulation.IWorldModule { [StateByHand(\"Write\")] private int _x; public string Id => \"m\"; public void Step(ZEngine.Simulation.World world, ZEngine.Simulation.InputFrame input) { } public void Write(ParamWriter writer) { } }")]
    public async Task CorrectStateTypesAreAccepted(string source) => Assert.Empty(await Analyze(source));

    private static Type Load(string source)
    {
        var (_, compilation) = Generate(source);
        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
        image.Position = 0;
        return new AssemblyLoadContext("probe", isCollectible: true).LoadFromStream(image).GetType("Probe.Game.Driver")!;
    }

    private static string Call(Type driver, string method, object argument) => (string)driver.GetMethod(method, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [argument])!;

    private static (string Text, Compilation Compilation) Generate(string source)
    {
        var driver = CSharpGeneratorDriver.Create(new StateGenerator()).RunGeneratorsAndUpdateCompilation(Compile(source), out var compilation, out var diagnostics);
        Assert.Empty(diagnostics);
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning));
        return (string.Join('\n', driver.GetRunResult().GeneratedTrees.OrderBy(tree => tree.FilePath, StringComparer.Ordinal).Select(tree => tree.ToString())), compilation);
    }

    private static CSharpCompilation Compile(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Select(path => MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create("Probe.Game", [CSharpSyntaxTree.ParseText(source)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static async Task<ImmutableArray<Diagnostic>> Analyze(string source) => await Compile(source).WithAnalyzers([new StateAnalyzer()]).GetAnalyzerDiagnosticsAsync();
}
