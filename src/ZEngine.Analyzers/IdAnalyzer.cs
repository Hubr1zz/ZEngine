using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace ZEngine.Analyzers;

/// <summary>
/// D17 reference ids declared with <c>[ZEngine.Id("module.name")]</c> (<c>docs/并行开发设计.md</c> 4.3, 4.4):
/// ZE0010 format, ZE0011 duplicate in the compilation, ZE0012 reserved or renamed-away name (from the <c>*.ids</c>
/// additional files), ZE0013 form the text tools can read, ZE0014 an id constant whose value differs from its id,
/// ZE0015 malformed <c>*.ids</c> file, ZE0016 an id declared inside <c>#if</c> (only active branches are visible here;
/// <c>ZTestbed ids check</c> also reports inactive ones).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class IdAnalyzer : DiagnosticAnalyzer
{
    public const string FormatId = "ZE0010";
    public const string DuplicateId = "ZE0011";
    public const string ReservedId = "ZE0012";
    public const string FormId = "ZE0013";
    public const string ConstantId = "ZE0014";
    public const string RegistryId = "ZE0015";
    public const string ConditionalId = "ZE0016";
    public const string AttributeName = "ZEngine.IdAttribute";

    private const string Category = "Ids";

    private static readonly DiagnosticDescriptor _format = Rule(FormatId, "Invalid id", "Id '{0}' is invalid: expected lower-case segments [a-z][a-z0-9_]* joined by '.', at least two, the first being the module (module.name)");
    private static readonly DiagnosticDescriptor _duplicate = Rule(DuplicateId, "Duplicate id", "Id '{0}' is declared more than once in this assembly", WellKnownDiagnosticTags.CompilationEnd);
    private static readonly DiagnosticDescriptor _reserved = Rule(ReservedId, "Reserved id", "Id '{0}' may not be used: {1} in {2}. A deleted or renamed-away name is never reused; if you just ran 'ZTestbed ids delete', remove this declaration");
    private static readonly DiagnosticDescriptor _form = Rule(FormId, "Id not written as [Id(\"...\")]", "Write the id as [Id(\"module.name\")] with one plain string literal (no constants, aliases, verbatim, raw or interpolated strings), so the id tools can find it in text");
    private static readonly DiagnosticDescriptor _constant = Rule(ConstantId, "Id constant differs from its id", "Constant '{0}' has the value '{1}' but is declared with [Id(\"{2}\")]; they must be equal (change ids only with 'ZTestbed ids rename')");
    private static readonly DiagnosticDescriptor _registry = Rule(RegistryId, "Malformed ids file", "{0}", WellKnownDiagnosticTags.CompilationEnd);

    private static readonly DiagnosticDescriptor _conditional = Rule(ConditionalId, "Id inside #if", "Id '{0}' is declared inside #if; ids must not depend on conditional compilation (the id tools read the text and would see every branch)");

    private static readonly ImmutableHashSet<string> _allowedNames = ImmutableHashSet.Create(StringComparer.Ordinal, "Id", "IdAttribute", "ZEngine.Id", "ZEngine.IdAttribute", "global::ZEngine.Id", "global::ZEngine.IdAttribute");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(_format, _duplicate, _reserved, _form, _constant, _registry, _conditional);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var attributeType = start.Compilation.GetTypeByMetadataName(AttributeName);
            if (attributeType == null)
                return;
            var registryErrors = new List<string>();
            var retired = ReadRegistries(start.Options.AdditionalFiles, registryErrors, start.CancellationToken);
            var declarations = new ConcurrentBag<(string Id, Location Location)>();
            start.RegisterSyntaxNodeAction(node => AnalyzeAttribute(node, attributeType, retired, declarations), SyntaxKind.Attribute);
            start.RegisterCompilationEndAction(end =>
            {
                foreach (var error in registryErrors)
                    end.ReportDiagnostic(Diagnostic.Create(_registry, Location.None, error));
                foreach (var group in declarations.GroupBy(d => d.Id, StringComparer.Ordinal).Where(g => g.Count() > 1))
                {
                    foreach (var declaration in group.OrderBy(d => d.Location.SourceTree?.FilePath, StringComparer.Ordinal).ThenBy(d => d.Location.SourceSpan.Start).Skip(1))
                        end.ReportDiagnostic(Diagnostic.Create(_duplicate, declaration.Location, group.Key));
                }
            });
        });
    }

    /// <summary>Same rule as ZEngine.IdAttribute.IsValid (the analyzer cannot reference ZEngine.Core).</summary>
    public static bool IsValid(string id)
    {
        var segments = id.Split('.');
        if (segments.Length < 2)
            return false;
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment[0] < 'a' || segment[0] > 'z')
                return false;
            if (!segment.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_'))
                return false;
        }
        return true;
    }

    private static void AnalyzeAttribute(SyntaxNodeAnalysisContext context, INamedTypeSymbol attributeType, Dictionary<string, (string Reason, string File)> retired, ConcurrentBag<(string, Location)> declarations)
    {
        var attribute = (AttributeSyntax)context.Node;
        var constructor = context.SemanticModel.GetSymbolInfo(attribute, context.CancellationToken).Symbol as IMethodSymbol;
        if (!SymbolEqualityComparer.Default.Equals(constructor?.ContainingType, attributeType))
            return;
        var arguments = attribute.ArgumentList?.Arguments ?? default;
        LiteralExpressionSyntax? literal = null;
        if (arguments.Count == 1 && arguments[0].NameEquals == null && arguments[0].NameColon == null)
            literal = arguments[0].Expression as LiteralExpressionSyntax;
        var name = string.Concat(attribute.Name.ToString().Where(c => !char.IsWhiteSpace(c)));
        if (literal == null || !literal.Token.IsKind(SyntaxKind.StringLiteralToken) || literal.Token.Text[0] != '"' || !_allowedNames.Contains(name))
        {
            context.ReportDiagnostic(Diagnostic.Create(_form, attribute.GetLocation()));
            return;
        }
        var id = literal.Token.ValueText;
        var location = literal.GetLocation();
        declarations.Add((id, location));
        if (!IsValid(id))
            context.ReportDiagnostic(Diagnostic.Create(_format, location, id));
        if (retired.TryGetValue(id, out var entry))
            context.ReportDiagnostic(Diagnostic.Create(_reserved, location, id, entry.Reason, entry.File));
        if (IsInsideIf(attribute, context.CancellationToken))
            context.ReportDiagnostic(Diagnostic.Create(_conditional, location, id));
        if (attribute.Parent?.Parent is not FieldDeclarationSyntax field || !field.Modifiers.Any(SyntaxKind.ConstKeyword))
            return;
        foreach (var variable in field.Declaration.Variables)
        {
            if (context.SemanticModel.GetDeclaredSymbol(variable, context.CancellationToken) is IFieldSymbol { HasConstantValue: true, ConstantValue: string value } symbol && value != id)
                context.ReportDiagnostic(Diagnostic.Create(_constant, variable.GetLocation(), symbol.Name, value, id));
        }
    }

    private static bool IsInsideIf(SyntaxNode node, System.Threading.CancellationToken cancellation)
    {
        var depth = 0;
        var root = (CSharpSyntaxNode)node.SyntaxTree.GetRoot(cancellation);
        for (var directive = root.GetFirstDirective(); directive != null && directive.SpanStart < node.SpanStart; directive = directive.GetNextDirective())
        {
            if (directive.IsKind(SyntaxKind.IfDirectiveTrivia))
                depth++;
            else if (directive.IsKind(SyntaxKind.EndIfDirectiveTrivia))
                depth--;
        }
        return depth > 0;
    }

    // "renamed.<id> = <new>" and "reserved.<id> = <reason>" lines; full validation is done by ZTestbed ids check.
    internal static Dictionary<string, (string Reason, string File)> ReadRegistries(ImmutableArray<AdditionalText> files, List<string> errors, System.Threading.CancellationToken cancellation)
    {
        var retired = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var file in files.Where(f => f.Path.EndsWith(".ids", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            var text = file.GetText(cancellation);
            if (text == null)
                continue;
            var fileName = System.IO.Path.GetFileName(file.Path);
            foreach (var line in text.Lines)
            {
                var content = line.ToString();
                var hash = content.IndexOf('#');
                if (hash >= 0)
                    content = content.Substring(0, hash);
                content = content.Trim();
                if (content.Length == 0)
                    continue;
                var equals = content.IndexOf('=');
                var key = equals < 0 ? "" : content.Substring(0, equals).Trim();
                var value = equals < 0 ? "" : content.Substring(equals + 1).Trim();
                if (key.StartsWith("renamed.", StringComparison.Ordinal))
                {
                    retired[key.Substring("renamed.".Length)] = ("renamed to '" + value + "'", fileName);
                    continue;
                }
                if (key.StartsWith("reserved.", StringComparison.Ordinal))
                {
                    retired[key.Substring("reserved.".Length)] = ("reserved (" + value + ")", fileName);
                    continue;
                }
                errors.Add($"{file.Path}({line.LineNumber + 1}): expected 'renamed.<id> = <new id>' or 'reserved.<id> = deleted', got '{content}'");
            }
        }
        return retired;
    }

    private static DiagnosticDescriptor Rule(string id, string title, string message, params string[] tags) => new(id, title, message, Category, DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: tags);
}
