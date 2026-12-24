using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace ZEngine.Analyzers;

/// <summary>
/// Rules of simulation state types (docs/模拟状态与回放格式.md 2.1 节): ZE0040 type the generator cannot extend,
/// ZE0041 instance field that says neither that it is state nor that it is not, ZE0042 unsupported member type, ZE0043
/// invalid or repeated key, ZE0044 member that cannot be assigned when reading, ZE0045 wrong option or reason, ZE0046
/// state attribute where it does nothing, ZE0047 world module that is not a <c>[State]</c> type.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class StateAnalyzer : DiagnosticAnalyzer
{
    public const string TypeId = "ZE0040";
    public const string UnclassifiedId = "ZE0041";
    public const string MemberTypeId = "ZE0042";
    public const string KeyId = "ZE0043";
    public const string AssignId = "ZE0044";
    public const string OptionId = "ZE0045";
    public const string MisplacedId = "ZE0046";
    public const string ModuleId = "ZE0047";

    internal static readonly DiagnosticDescriptor TypeRule = Rule(TypeId, "Invalid state type", "State type '{0}' cannot be used: {1}");
    internal static readonly DiagnosticDescriptor UnclassifiedRule = Rule(UnclassifiedId, "Field without a state classification", "'{0}' of state type '{1}' says neither that it is state nor that it is not: add [StateField(\"key\")], [StateByHand(\"where it is written\")] or [NotState(\"why\")]");
    internal static readonly DiagnosticDescriptor MemberTypeRule = Rule(MemberTypeId, "Unsupported state member type", "'{0}' has type '{1}', which [StateField] cannot write: supported are bool, integers, float, string, enums without [Flags] or equal values, Vector2/3/4, Quaternion, structs with static bool TryParse(string, out T), [State] types that have a [StateField] and a parameterless constructor, and arrays, List and ImmutableArray of these");
    internal static readonly DiagnosticDescriptor KeyRule = Rule(KeyId, "Invalid state key", "State key '{0}' of '{1}' {2}");
    internal static readonly DiagnosticDescriptor AssignRule = Rule(AssignId, "State member cannot be assigned", "'{0}' cannot be read back from the state: {1}");
    internal static readonly DiagnosticDescriptor OptionRule = Rule(OptionId, "Invalid state attribute", "The state attribute of '{0}' is wrong: {1}");
    private static readonly DiagnosticDescriptor _misplaced = Rule(MisplacedId, "State attribute without effect", "'{0}' has a state attribute but is not an instance field or auto-property of a [State] type, so the attribute does nothing");
    private static readonly DiagnosticDescriptor _module = Rule(ModuleId, "World module without [State]", "World module '{0}' must be a [State] type, so that each of its fields says whether it is state");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(TypeRule, UnclassifiedRule, MemberTypeRule, KeyRule, AssignRule, OptionRule, _misplaced, _module);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (start.Compilation.GetTypeByMetadataName(StateModel.StateAttribute) == null)
                return;
            var module = start.Compilation.GetTypeByMetadataName(StateModel.WorldModule);
            start.RegisterSymbolAction(symbol => AnalyzeType(symbol, module), SymbolKind.NamedType);
            start.RegisterSymbolAction(AnalyzeMember, SymbolKind.Field, SymbolKind.Property);
        });
    }

    private static void AnalyzeType(SymbolAnalysisContext context, INamedTypeSymbol? module)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (StateModel.Has(type, StateModel.StateAttribute))
        {
            StateModel.Read(type, context.ReportDiagnostic, context.CancellationToken);
            return;
        }
        if (module != null && type.TypeKind is TypeKind.Class or TypeKind.Struct && type.AllInterfaces.Contains(module, SymbolEqualityComparer.Default))
            context.ReportDiagnostic(Diagnostic.Create(_module, type.Locations.FirstOrDefault(), type.Name));
    }

    private static void AnalyzeMember(SymbolAnalysisContext context)
    {
        var member = context.Symbol;
        if (member.IsImplicitlyDeclared || !(StateModel.Has(member, StateModel.StateFieldAttribute) || StateModel.Has(member, StateModel.StateByHandAttribute) || StateModel.Has(member, StateModel.NotStateAttribute)))
            return;
        var type = member.ContainingType;
        var isData = StateModel.Has(type, StateModel.StateAttribute) && StateModel.DataFields(type).Any(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol ?? field, member));
        if (!isData)
            context.ReportDiagnostic(Diagnostic.Create(_misplaced, member.Locations.FirstOrDefault(), member.Name));
    }

    private static DiagnosticDescriptor Rule(string id, string title, string message) => new(id, title, message, "State", DiagnosticSeverity.Error, isEnabledByDefault: true);
}
