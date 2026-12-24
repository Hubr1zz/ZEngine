using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using ZEngine.Analyzers;

namespace ZEngine.Tests;

public sealed class AnalyzerTests
{
    private const string Marker = """
        namespace ZEngine { [System.AttributeUsage(System.AttributeTargets.Assembly)] public sealed class DeterministicAssemblyAttribute : System.Attribute { } }
        """;

    private const string Body = """
        public class C
        {
            static int _counter;
            static readonly int _fixed = 1;
            const int Limit = 2;
            static int Mutable { get; set; }
            static int ReadOnly { get; } = 3;
            int _instance;
            public int Sum() => _counter + _fixed + Limit + Mutable + ReadOnly + _instance++;
        }
        """;

    [Fact]
    public async Task ReportsStaticMutableFieldsInDeterministicAssembly()
    {
        var diagnostics = await Analyze("[assembly: ZEngine.DeterministicAssembly]\n" + Marker + "\n" + Body);
        Assert.Equal(["Mutable", "_counter"], diagnostics.Select(d => d.GetMessage().Split('\'')[1]).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.All(diagnostics, d => Assert.Equal(StaticMutableFieldAnalyzer.DiagnosticId, d.Id));
        Assert.All(diagnostics, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
    }

    [Fact]
    public async Task IgnoresAssembliesWithoutMarker()
    {
        Assert.Empty(await Analyze(Marker + "\n" + Body));
    }

    // D17 ids. The probe declares its own ZEngine.IdAttribute, as ZEngine.Core does.
    private const string IdStub = """
        namespace ZEngine { [System.AttributeUsage(System.AttributeTargets.All)] public sealed class IdAttribute : System.Attribute { public IdAttribute(string value) { } } }
        """;

    [Fact]
    public async Task IdsInValidFormAreAccepted()
    {
        const string source = IdStub + """

            namespace Probe
            {
                using ZEngine;
                [Id("probe.thing")] public struct Thing { }
                public static class Actions
                {
                    [Id("probe.jump")] public const string Jump = "probe.jump";
                    [ZEngine.Id("probe.move_x")] public static readonly int MoveX = 1;
                    [global::ZEngine.IdAttribute("probe.move_z")] public static int MoveZ => 2;
                }
            }
            """;
        Assert.Empty(await AnalyzeIds(source));
    }

    [Fact]
    public async Task ReportsInvalidIdFormats()
    {
        const string source = IdStub + """

            namespace Probe
            {
                using ZEngine;
                [Id("jump")] public struct A { }
                [Id("Probe.jump")] public struct B { }
                [Id("probe..jump")] public struct C { }
                [Id("probe.1jump")] public struct D { }
            }
            """;
        var diagnostics = await AnalyzeIds(source);
        Assert.Equal(4, diagnostics.Length);
        Assert.All(diagnostics, d => Assert.Equal(IdAnalyzer.FormatId, d.Id));
        Assert.All(diagnostics, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
    }

    [Fact]
    public async Task ReportsDuplicateIdsInOneAssembly()
    {
        const string source = IdStub + """

            namespace Probe
            {
                using ZEngine;
                [Id("probe.same")] public struct A { }
                [Id("probe.same")] public struct B { }
                [Id("other.same")] public struct C { }
            }
            """;
        var diagnostic = Assert.Single(await AnalyzeIds(source));
        Assert.Equal(IdAnalyzer.DuplicateId, diagnostic.Id);
        Assert.Contains("probe.same", diagnostic.GetMessage());
    }

    [Fact]
    public async Task ReportsReservedAndRenamedAwayIds()
    {
        const string source = IdStub + """

            namespace Probe
            {
                using ZEngine;
                [Id("probe.gone")] public struct A { }
                [Id("probe.old")] public struct B { }
                [Id("probe.kept")] public struct C { }
            }
            """;
        const string registry = "# comment\nrenamed.probe.old = probe.new\nreserved.probe.gone = deleted\n";
        var diagnostics = await AnalyzeIds(source, ("ids/probe.ids", registry), ("other/notes.txt", "reserved.probe.kept = deleted\n"));
        Assert.Equal(["probe.gone", "probe.old"], diagnostics.Select(d => d.GetMessage().Split('\'')[1]).Order(StringComparer.Ordinal).ToArray());
        Assert.All(diagnostics, d => Assert.Equal(IdAnalyzer.ReservedId, d.Id));
    }

    [Fact]
    public async Task ReportsMalformedRegistry()
    {
        var diagnostic = Assert.Single(await AnalyzeIds(IdStub, ("ids/probe.ids", "probe.x = 1\n")));
        Assert.Equal(IdAnalyzer.RegistryId, diagnostic.Id);
    }

    [Fact]
    public async Task ReportsIdsTheTextToolsCannotRead()
    {
        const string source = IdStub + """"

            namespace Probe
            {
                using ZEngine;
                using Alias = ZEngine.IdAttribute;
                public static class Names { public const string Value = "probe.c"; }
                [Id(Names.Value)] public struct A { }
                [Id(@"probe.b")] public struct B { }
                [Alias("probe.d")] public struct D { }
                [Id("""probe.e""")] public struct E { }
                [Id(value: "probe.f")] public struct F { }
            }
            """";
        var diagnostics = await AnalyzeIds(source);
        Assert.Equal(5, diagnostics.Length);
        Assert.All(diagnostics, d => Assert.Equal(IdAnalyzer.FormId, d.Id));
    }

    [Fact]
    public async Task ReportsIdConstantWithDifferentValue()
    {
        const string source = IdStub + """

            namespace Probe
            {
                using ZEngine;
                public static class Actions
                {
                    [Id("probe.jump")] public const string Jump = "probe.leap";
                }
            }
            """;
        var diagnostic = Assert.Single(await AnalyzeIds(source));
        Assert.Equal(IdAnalyzer.ConstantId, diagnostic.Id);
        Assert.Contains("probe.leap", diagnostic.GetMessage());
    }

    [Fact]
    public async Task ReportsIdsInsideIf()
    {
        const string source = IdStub + """

            namespace Probe
            {
                using ZEngine;
            #if !NEVER_DEFINED
                [Id("probe.conditional")] public struct A { }
            #else
                [Id("probe.inactive")] public struct B { }
            #endif
                [Id("probe.plain")] public struct C { }
            }
            """;
        var diagnostic = Assert.Single(await AnalyzeIds(source));
        Assert.Equal(IdAnalyzer.ConditionalId, diagnostic.Id);
        Assert.Contains("probe.conditional", diagnostic.GetMessage());
    }

    [Fact]
    public async Task IdRulesNeedTheAttributeType()
    {
        Assert.Empty(await AnalyzeIds("namespace Probe { public sealed class IdAttribute : System.Attribute { public IdAttribute(string v) { } } [Id(\"x\")] public struct A { } }"));
    }

    private static Task<ImmutableArray<Diagnostic>> Analyze(string source) => Run(source, new StaticMutableFieldAnalyzer(), []);

    private static Task<ImmutableArray<Diagnostic>> AnalyzeIds(string source, params (string Path, string Text)[] additionalFiles) => Run(source, new IdAnalyzer(), additionalFiles);

    private static async Task<ImmutableArray<Diagnostic>> Run(string source, DiagnosticAnalyzer analyzer, (string Path, string Text)[] additionalFiles)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("Probe", [CSharpSyntaxTree.ParseText(source)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var options = new AnalyzerOptions([.. additionalFiles.Select(f => (AdditionalText)new InMemoryText(f.Path, f.Text))]);
        var withAnalyzers = compilation.WithAnalyzers([analyzer], options);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText
    {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }
}
