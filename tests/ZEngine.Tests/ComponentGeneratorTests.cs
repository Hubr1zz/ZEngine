using System.Collections.Immutable;
using System.Numerics;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using ZEngine.Analyzers;
using ZEngine.Core.Scenes;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary><see cref="ComponentGenerator"/> and the rules ZE0020 to ZE0026 of <see cref="ComponentAnalyzer"/>.</summary>
public sealed class ComponentGeneratorTests
{
    // One field of every kind, with everything an attribute can say.
    private const string EveryKind = """
        using System.Numerics;
        using ZEngine.Core.Scenes;

        namespace Probe.Game;

        public enum Mood
        {
            Calm,
            VeryAngry,
        }

        [Component("guard", Hint = "Stands \"watch\".")]
        public struct Guard
        {
            [Field("awake")] public bool Awake = true;
            [Field("count", Min = 1, Max = 9)] public int Count = 3;
            [Field("seed")] public ulong Seed = 7;
            [Field("reach", Unit = "m", Min = 0, Hint = "How far.")] public float Reach = 1.5f;
            [Field("offset")] public Vector2 Offset;
            [Field("post")] public Vector3 Post = new(1f, 2f, 3f);
            [Field("extra")] public Vector4 Extra;
            [Field("color", Color = true)] public Vector3 Color = Vector3.One;
            [Field("mood")] public Mood Mood = Mood.VeryAngry;
            [Field("title")] public string Title = "";
            [Field("plan", Asset = ".params .plan")] public string Plan = "";
            [Field("leader")] public EntityRef Leader;

            public Guard()
            {
            }
        }

        [Component("bell")]
        internal struct Bell
        {
            [Field("loud")] public float Loud;
        }
        """;

    [Fact]
    public void GeneratedTypesConvertEveryKindOfField()
    {
        var registry = Register(EveryKind, "Probe.Game.GameComponents");
        Assert.Equal(["bell", "guard"], registry.Types.Select(type => type.Id));
        var guard = registry.Find("guard")!;
        Assert.Equal("Stands \"watch\".", guard.Hint);
        Assert.Equal(
            [
                ("awake", FieldKind.Bool, "1"), ("count", FieldKind.Int, "3"), ("seed", FieldKind.UInt64, "7"), ("reach", FieldKind.Float, "1.5"),
                ("offset", FieldKind.Vector2, "0 0"), ("post", FieldKind.Vector3, "1 2 3"), ("extra", FieldKind.Vector4, "0 0 0 0"), ("color", FieldKind.Color, "1 1 1"),
                ("mood", FieldKind.Enum, "very_angry"), ("title", FieldKind.String, "none"), ("plan", FieldKind.Asset, "none"), ("leader", FieldKind.Entity, "none"),
            ],
            guard.Fields.Select(field => (field.Name, field.Kind, field.DefaultText)));
        var reach = guard.Find("reach")!;
        Assert.Equal(("m", 0.0, double.PositiveInfinity, "How far."), (reach.Unit, reach.Min, reach.Max, reach.Hint));
        Assert.Equal(["calm", "very_angry"], guard.Find("mood")!.Options);
        Assert.Equal(".params .plan", guard.Find("plan")!.AssetExtensions);
        Assert.False(guard.Find("count")!.IsValid("10", out var error));
        Assert.Contains("1..9", error);
        Assert.False(guard.Find("plan")!.IsValid("a.txt", out _));
        Assert.False(guard.Find("leader")!.IsValid("guard", out _));
        Assert.True(guard.Find("leader")!.IsValid("entity.boss", out _));

        // The whole way through scene text: a new entity with the defaults, then the same text back.
        var file = SceneFile.Parse("entity.a.guard.mood = calm\n", "a.scene", registry);
        Assert.Equal(guard.Fields.Count - 1, file.MissingFields.Count);
        Assert.Equal(file.ToText(), SceneFile.Parse(file.ToText(), "a.scene", registry).ToText());
    }

    /// <summary>The output is compared as text, so an accidental change of the generated code shows up in review.</summary>
    [Fact]
    public void GeneratedCodeIsStable()
    {
        var (generated, _) = Generate("""
            using ZEngine.Core.Scenes;

            namespace Probe.Game;

            [Component("bell", Hint = "Rings.")]
            public struct Bell
            {
                [Field("loud", Unit = "dB", Min = 0)] public float Loud;
                [Field("ringer")] public EntityRef Ringer;
            }
            """);
        Assert.Contains("registry.Add(", generated);
        var path = Path.Combine(TestRepo.Root, "tests", "ZEngine.Tests", "Snapshots", "component_generator.txt");
        if (Environment.GetEnvironmentVariable("ZENGINE_UPDATE_SNAPSHOTS") == "1")
            File.WriteAllText(path, generated);
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), generated);
    }

    [Fact]
    public void AnAssemblyWithoutComponentsGetsNothing() => Assert.Equal("", Generate("namespace Probe; public struct Plain { }").Text);

    [Theory]
    [InlineData("[Component(\"a\")] public struct A { }", ComponentAnalyzer.TypeId)]
    [InlineData("[Component(\"a\")] public struct A<T> { [Field(\"x\")] public float X; }", ComponentAnalyzer.TypeId)]
    [InlineData("public static class Outer { [Component(\"a\")] private struct A { [Field(\"x\")] public float X; } }", ComponentAnalyzer.TypeId)]
    [InlineData("[Component(\"Light\")] public struct A { [Field(\"x\")] public float X; }", ComponentAnalyzer.NameId)]
    [InlineData("[Component(\"override\")] public struct A { [Field(\"x\")] public float X; }", ComponentAnalyzer.NameId)]
    [InlineData("[Component(\"a\")] public struct A { [Field(\"x.y\")] public float X; }", ComponentAnalyzer.NameId)]
    [InlineData("[Component(\"a\")] public struct A { [Field(\"x\")] public float X; [Field(\"x\")] public float Y; }", ComponentAnalyzer.DuplicateId)]
    [InlineData("[Component(\"a\")] public struct A { [Field(\"x\")] public float X; } [Component(\"a\")] public struct B { [Field(\"x\")] public float X; }", ComponentAnalyzer.DuplicateId)]
    [InlineData("public static class N { public const string Name = \"a\"; } [Component(N.Name)] public struct A { [Field(\"x\")] public float X; }", ComponentAnalyzer.FormId)]
    [InlineData("[Component(\"a\")] public struct A { [Field(\"x\")] public double X; }", ComponentAnalyzer.FieldTypeId)]
    [InlineData("[Component(\"a\")] public struct A { [Field(\"x\")] public float X; public float Forgotten; }", ComponentAnalyzer.MissingFieldId)]
    public async Task ProblemsAreReported(string source, string expected)
    {
        var diagnostics = await Analyze("using ZEngine.Core.Scenes;\nnamespace Probe;\n" + source);
        Assert.Contains(expected, diagnostics.Select(diagnostic => diagnostic.Id));
        Assert.All(diagnostics, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
    }

    [Fact]
    public async Task CorrectComponentsAreAcceptedAndRetiredNamesAreNot()
    {
        Assert.Empty(await Analyze(EveryKind));
        var diagnostics = await Analyze(EveryKind, ("ids/component.ids", "renamed.component.guard.post = component.guard.place\nreserved.component.bell = deleted\n"));
        Assert.Equal(["component.bell", "component.guard.post"], diagnostics.Select(diagnostic => diagnostic.GetMessage().Split('\'')[1]).Order(StringComparer.Ordinal));
        Assert.All(diagnostics, diagnostic => Assert.Equal(ComponentAnalyzer.ReservedId, diagnostic.Id));
    }

    /// <summary>The engine's own components survive text unchanged, value by value.</summary>
    [Fact]
    public void ValuesRoundTripThroughText()
    {
        var type = TestScenes.Registry.Get<LightComponent>();
        var light = new LightComponent { Color = new Vector3(0.1f, 1f / 3f, 1f), Intensity = 1234.5678f, Type = LightType.Spot, VolRange = float.Epsilon };
        var file = SceneFile.Create("a.scene", TestScenes.Registry);
        file.AddEntity("entity.a");
        file.SetComponent("entity.a", light);
        Assert.Equal(light, ComposedScene.Compose([SceneFile.Parse(file.ToText(), "a.scene", TestScenes.Registry)], new PrefabLibrary(TestScenes.Registry)).Find("entity.a")!.Get<LightComponent>());
        Assert.Equal("light", type.Id);
    }

    /// <summary>Every field the engine offers says what it is for; the editor has nothing else to show.</summary>
    [Fact]
    public void EveryEngineFieldHasAHint()
    {
        Assert.Empty(TestScenes.Registry.Types.Where(type => type.Hint.Length == 0).Select(type => type.Id));
        Assert.Empty(TestScenes.Registry.Types.SelectMany(type => type.Fields.Where(field => field.Hint.Length == 0).Select(field => $"{type.Id}.{field.Name}")));
    }

    private static ComponentRegistry Register(string source, string generatedClass)
    {
        var (_, compilation) = Generate(source);
        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
        image.Position = 0;
        var type = new AssemblyLoadContext("probe", isCollectible: true).LoadFromStream(image).GetType(generatedClass)!;
        var registry = new ComponentRegistry();
        type.GetMethod("Register", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [registry]);
        return registry;
    }

    private static (string Text, Compilation Compilation) Generate(string source)
    {
        var driver = CSharpGeneratorDriver.Create(new ComponentGenerator()).RunGeneratorsAndUpdateCompilation(Compile(source, "Probe.Game"), out var compilation, out var diagnostics);
        Assert.Empty(diagnostics);
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning));
        return (string.Join('\n', driver.GetRunResult().GeneratedTrees.Select(tree => tree.ToString())), compilation);
    }

    private static CSharpCompilation Compile(string source, string assembly)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Select(path => MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create(assembly, [CSharpSyntaxTree.ParseText(source)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static async Task<ImmutableArray<Diagnostic>> Analyze(string source, params (string Path, string Text)[] registries)
    {
        var options = new AnalyzerOptions([.. registries.Select(file => (AdditionalText)new InMemoryText(file.Path, file.Text))]);
        return await Compile(source, "Probe").WithAnalyzers([new ComponentAnalyzer()], options).GetAnalyzerDiagnosticsAsync();
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText
    {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }
}
