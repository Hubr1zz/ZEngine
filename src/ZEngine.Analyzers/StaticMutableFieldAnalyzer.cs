using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace ZEngine.Analyzers;

/// <summary>
/// ZE0001: static fields that are neither const nor readonly are shared mutable state and break determinism.
/// Includes backing fields of static auto-properties with a setter (reported on the property).
/// Only reported inside assemblies marked with [assembly: ZEngine.DeterministicAssembly].
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class StaticMutableFieldAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "ZE0001";
    public const string MarkerAttribute = "ZEngine.DeterministicAssemblyAttribute";

    private static readonly DiagnosticDescriptor _rule = new(
        DiagnosticId,
        "Static mutable field in deterministic assembly",
        "Static field '{0}' is mutable; deterministic assemblies must not hold static mutable state (make it const or readonly, or move it into an instance)",
        "Determinism",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(_rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (!IsDeterministic(start.Compilation))
                return;
            start.RegisterSymbolAction(AnalyzeType, SymbolKind.NamedType);
        });
    }

    private static bool IsDeterministic(Compilation compilation)
    {
        foreach (var attribute in compilation.Assembly.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() == MarkerAttribute)
                return true;
        }
        return false;
    }

    // Type-level so implicitly declared backing fields (not visited by field symbol actions) are covered.
    private static void AnalyzeType(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        foreach (var member in type.GetMembers())
        {
            if (member is not IFieldSymbol field)
                continue;
            if (!field.IsStatic || field.IsConst || field.IsReadOnly)
                continue;
            var reported = field.AssociatedSymbol ?? field;
            foreach (var location in reported.Locations)
            {
                if (location.IsInSource)
                    context.ReportDiagnostic(Diagnostic.Create(_rule, location, reported.Name));
            }
        }
    }
}
