using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace ZEngine.Analyzers;

/// <summary>
/// Rules of scene components (docs/场景格式.md), the reasons why <see cref="ComponentGenerator"/> would leave one out:
/// ZE0020 not a usable struct, ZE0021 invalid name, ZE0022 duplicate name, ZE0023 name not a plain string literal,
/// ZE0024 unsupported field type, ZE0025 field without <c>[Field]</c>, ZE0026 reserved or renamed-away name
/// (<c>ids/component.ids</c>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ComponentAnalyzer : DiagnosticAnalyzer
{
    public const string TypeId = "ZE0020";
    public const string NameId = "ZE0021";
    public const string DuplicateId = "ZE0022";
    public const string FormId = "ZE0023";
    public const string FieldTypeId = "ZE0024";
    public const string MissingFieldId = "ZE0025";
    public const string ReservedId = "ZE0026";

    internal static readonly DiagnosticDescriptor TypeRule = Rule(TypeId, "Invalid component type", "Component '{0}' must be a non-generic, non-readonly struct, public or internal, with at least one [Field]");
    internal static readonly DiagnosticDescriptor NameRule = Rule(NameId, "Invalid component name", "'{0}' is not a valid component or field name: expected one segment [a-z][a-z0-9_]*, and not parent, prefab or override for a component");
    internal static readonly DiagnosticDescriptor DuplicateRule = Rule(DuplicateId, "Duplicate component name", "'{0}' is declared more than once", WellKnownDiagnosticTags.CompilationEnd);
    internal static readonly DiagnosticDescriptor FormRule = Rule(FormId, "Component name not written as a literal", "Write [Component(\"name\")] or [Field(\"name\")], alone in its brackets and with the name first as a plain string literal, so the id tools can find it in text");
    internal static readonly DiagnosticDescriptor FieldTypeRule = Rule(FieldTypeId, "Unsupported component field type", "Field '{0}' has type '{1}'; scene text supports bool, int, ulong, float, Vector2/3/4, string, EntityRef and enums (Color needs a Vector3, Asset a string)");
    internal static readonly DiagnosticDescriptor MissingFieldRule = Rule(MissingFieldId, "Component member without [Field]", "'{0}' would be lost in scene text: every instance field of a component must be a writable public or internal field with [Field(\"name\")]");
    private static readonly DiagnosticDescriptor _reserved = Rule(ReservedId, "Reserved component name", "'{0}' may not be used: {1} in {2}. A deleted or renamed-away name is never reused");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(TypeRule, NameRule, DuplicateRule, FormRule, FieldTypeRule, MissingFieldRule, _reserved);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (start.Compilation.GetTypeByMetadataName(ComponentModel.ComponentAttribute) == null)
                return;
            var retired = IdAnalyzer.ReadRegistries(start.Options.AdditionalFiles, [], start.CancellationToken);
            var components = new ConcurrentBag<ComponentModel.Name>();
            start.RegisterSymbolAction(symbol => Analyze(symbol, retired, components), SymbolKind.NamedType);
            start.RegisterCompilationEndAction(end =>
            {
                foreach (var group in components.GroupBy(name => name.Id, StringComparer.Ordinal).Where(group => group.Count() > 1))
                {
                    foreach (var name in group.OrderBy(n => n.Location.SourceTree?.FilePath, StringComparer.Ordinal).ThenBy(n => n.Location.SourceSpan.Start).Skip(1))
                        end.ReportDiagnostic(Diagnostic.Create(DuplicateRule, name.Location, name.Id));
                }
            });
        });
    }

    private static void Analyze(SymbolAnalysisContext context, Dictionary<string, (string Reason, string File)> retired, ConcurrentBag<ComponentModel.Name> components)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (!type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == ComponentModel.ComponentAttribute))
            return;
        var names = new List<ComponentModel.Name>();
        ComponentModel.Read(type, context.ReportDiagnostic, names, context.CancellationToken);
        foreach (var name in names)
        {
            if (name.Field == null)
                components.Add(name);
            if (retired.TryGetValue(name.Id, out var entry))
                context.ReportDiagnostic(Diagnostic.Create(_reserved, name.Location, name.Id, entry.Reason, entry.File));
        }
    }

    private static DiagnosticDescriptor Rule(string id, string title, string message, params string[] tags) => new(id, title, message, "Components", DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: tags);
}
