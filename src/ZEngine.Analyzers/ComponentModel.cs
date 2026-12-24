using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ZEngine.Analyzers;

/// <summary>
/// Reads a <c>[Component]</c> struct (docs/场景格式.md) once for both users: <see cref="ComponentGenerator"/> takes the
/// generated code, <see cref="ComponentAnalyzer"/> the problems. Code is only complete when there are no problems.
/// </summary>
internal static class ComponentModel
{
    public const string ComponentAttribute = "ZEngine.Core.Scenes.ComponentAttribute";
    public const string FieldAttribute = "ZEngine.Core.Scenes.FieldAttribute";

    private static readonly string[] _reservedNames = ["parent", "prefab", "override", "removed"];

    /// <summary>A name written in an attribute: the component's own (<see cref="Field"/> null) or one of its fields.</summary>
    public readonly struct Name(string component, string? field, Location location)
    {
        public string Component { get; } = component;

        public string? Field { get; } = field;

        public Location Location { get; } = location;

        /// <summary>The D17 id: <c>component.light</c> or <c>component.light.range</c>.</summary>
        public string Id => Field == null ? "component." + Component : "component." + Component + "." + Field;
    }

    /// <summary>Generated declaration of the component, or null when it has problems.</summary>
    public static GeneratedComponent? Read(INamedTypeSymbol type, Action<Diagnostic>? report, List<Name>? names, CancellationToken cancellation)
    {
        var valid = true;
        void Problem(DiagnosticDescriptor rule, Location? location, params object[] arguments)
        {
            valid = false;
            report?.Invoke(Diagnostic.Create(rule, location, arguments));
        }

        var attribute = type.GetAttributes().First(a => a.AttributeClass?.ToDisplayString() == ComponentAttribute);
        var typeLocation = type.Locations.FirstOrDefault();
        if (type.TypeKind != TypeKind.Struct || type.IsReadOnly || type.IsGenericType || type.IsRefLikeType || !IsAccessible(type))
            Problem(ComponentAnalyzer.TypeRule, typeLocation, type.Name);
        var id = ReadName(attribute, cancellation, Problem);
        if (id == null)
            return null;
        names?.Add(new Name(id.Value.Text, null, id.Value.Location));
        if (_reservedNames.Contains(id.Value.Text) || !IsSegment(id.Value.Text))
            Problem(ComponentAnalyzer.NameRule, id.Value.Location, id.Value.Text);

        var typeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var fields = new StringBuilder();
        var fieldNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in type.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && !f.IsConst))
        {
            cancellation.ThrowIfCancellationRequested();
            var location = (field.AssociatedSymbol ?? field).Locations.FirstOrDefault();
            var fieldAttribute = field.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == FieldAttribute);
            if (fieldAttribute == null || field.IsReadOnly || field.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
            {
                Problem(ComponentAnalyzer.MissingFieldRule, location, (field.AssociatedSymbol ?? field).Name);
                continue;
            }
            var name = ReadName(fieldAttribute, cancellation, Problem);
            if (name == null)
                continue;
            names?.Add(new Name(id.Value.Text, name.Value.Text, name.Value.Location));
            if (!IsSegment(name.Value.Text))
                Problem(ComponentAnalyzer.NameRule, name.Value.Location, name.Value.Text);
            if (!fieldNames.Add(name.Value.Text))
                Problem(ComponentAnalyzer.DuplicateRule, name.Value.Location, "component." + id.Value.Text + "." + name.Value.Text);
            var kind = KindOf(field.Type, fieldAttribute);
            if (kind == null)
            {
                Problem(ComponentAnalyzer.FieldTypeRule, location, field.Name, field.Type.ToDisplayString());
                continue;
            }
            AppendField(fields, typeName, field, fieldAttribute, name.Value.Text, kind);
        }
        if (valid && fieldNames.Count == 0)
            Problem(ComponentAnalyzer.TypeRule, typeLocation, type.Name);
        if (!valid)
            return null;
        var accessibility = IsPublic(type) ? "public" : "internal";
        var property = ToPascalCase(id.Value.Text);
        var hint = Argument(attribute, "Hint") as string ?? "";
        var code = $"    /// <summary>Component <c>{id.Value.Text}</c>: <see cref=\"{typeName}\"/>.</summary>\n" +
            $"    {accessibility} static ComponentType<{typeName}> {property} {{ get; }} = new({Literal(id.Value.Text)}, {Literal(hint)}, new {typeName}(),\n    [\n{fields}    ]);\n";
        return new GeneratedComponent(id.Value.Text, property, code);
    }

    /// <summary>One segment of an id: <c>[a-z][a-z0-9_]*</c>.</summary>
    private static bool IsSegment(string text) => text.Length > 0 && text[0] is >= 'a' and <= 'z' && text.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');

    /// <summary>The name argument, which must be a plain string literal so that the id tools can find and rename it in text.</summary>
    private static (string Text, Location Location)? ReadName(AttributeData attribute, CancellationToken cancellation, ProblemReporter problem)
    {
        if (attribute.ApplicationSyntaxReference?.GetSyntax(cancellation) is not AttributeSyntax syntax)
            return null;
        var written = syntax.Name.ToString();
        var argument = syntax.ArgumentList?.Arguments.FirstOrDefault();
        if (written is "Component" or "Field" && syntax.Parent is AttributeListSyntax { Attributes.Count: 1 } && argument is { NameColon: null, NameEquals: null, Expression: LiteralExpressionSyntax literal } && literal.Token.IsKind(SyntaxKind.StringLiteralToken) && literal.Token.Text[0] == '"')
            return (literal.Token.ValueText, literal.GetLocation());
        problem(ComponentAnalyzer.FormRule, syntax.GetLocation());
        return null;
    }

    private delegate void ProblemReporter(DiagnosticDescriptor rule, Location? location, params object[] arguments);

    private static string? KindOf(ITypeSymbol type, AttributeData attribute)
    {
        var isColor = Argument(attribute, "Color") is true;
        var isAsset = Argument(attribute, "Asset") is string { Length: > 0 };
        var kind = type.SpecialType switch
        {
            SpecialType.System_Boolean => "Bool",
            SpecialType.System_Int32 => "Int",
            SpecialType.System_UInt64 => "UInt64",
            SpecialType.System_Single => "Float",
            SpecialType.System_String => isAsset ? "Asset" : "String",
            _ => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) switch
            {
                "global::System.Numerics.Vector2" => "Vector2",
                "global::System.Numerics.Vector3" => isColor ? "Color" : "Vector3",
                "global::System.Numerics.Vector4" => "Vector4",
                "global::ZEngine.Core.Scenes.EntityRef" => "Entity",
                _ => type.TypeKind == TypeKind.Enum ? "Enum" : null,
            },
        };
        if ((isColor && kind != "Color") || (isAsset && kind != "Asset"))
            return null;
        return kind;
    }

    private static void AppendField(StringBuilder code, string typeName, IFieldSymbol field, AttributeData attribute, string name, string kind)
    {
        code.Append("        new(").Append(Literal(name)).Append(", FieldKind.").Append(kind).Append(", static (in ").Append(typeName).Append(" c) => ");
        var access = "c." + field.Name;
        var options = "";
        if (kind == "Enum")
        {
            var enumName = field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var members = field.Type.GetMembers().OfType<IFieldSymbol>().Where(m => m.HasConstantValue).Select(m => (Member: enumName + "." + m.Name, Text: Literal(ToSnakeCase(m.Name)))).ToArray();
            code.Append(access).Append(" switch { ").Append(string.Concat(members.Select(m => m.Member + " => " + m.Text + ", "))).Append("_ => throw new System.InvalidOperationException(\"unnamed enum value\") }");
            code.Append(", static (ref ").Append(typeName).Append(" c, string text) => { switch (text) { ");
            code.Append(string.Concat(members.Select(m => "case " + m.Text + ": " + access + " = " + m.Member + "; return true; "))).Append("default: return false; } })");
            options = "Options = [" + string.Join(", ", members.Select(m => m.Text)) + "], ";
        }
        else
        {
            code.Append("FieldText.Format(").Append(access).Append("), static (ref ").Append(typeName).Append(" c, string text) => FieldText.TryParse(text, out ").Append(access).Append("))");
        }
        code.Append(" { ").Append(options);
        AppendText(code, "Unit", Argument(attribute, "Unit"));
        AppendText(code, "Hint", Argument(attribute, "Hint"));
        AppendText(code, "AssetExtensions", Argument(attribute, "Asset"));
        AppendNumber(code, "Min", Argument(attribute, "Min"));
        AppendNumber(code, "Max", Argument(attribute, "Max"));
        code.Append("},\n");
    }

    private static void AppendText(StringBuilder code, string name, object? value)
    {
        if (value is string { Length: > 0 } text)
            code.Append(name).Append(" = ").Append(Literal(text)).Append(", ");
    }

    private static void AppendNumber(StringBuilder code, string name, object? value)
    {
        if (value is double number && !double.IsInfinity(number) && !double.IsNaN(number))
            code.Append(name).Append(" = ").Append(number.ToString("R", CultureInfo.InvariantCulture)).Append("d, ");
    }

    private static object? Argument(AttributeData attribute, string name) => attribute.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value;

    private static string Literal(string text) => SymbolDisplay.FormatLiteral(text, true);

    private static bool IsAccessible(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current != null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
                return false;
        }
        return true;
    }

    private static bool IsPublic(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current != null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility != Accessibility.Public)
                return false;
        }
        return true;
    }

    private static string ToPascalCase(string id) => string.Concat(id.Split('_').Where(part => part.Length > 0).Select(part => char.ToUpperInvariant(part[0]) + part.Substring(1)));

    internal static string ToSnakeCase(string name)
    {
        var text = new StringBuilder();
        foreach (var c in name)
        {
            if (char.IsUpper(c) && text.Length > 0)
                text.Append('_');
            text.Append(char.ToLowerInvariant(c));
        }
        return text.ToString();
    }
}

/// <summary>Generated declaration of one component; compared by value so unchanged components do not regenerate.</summary>
internal sealed record GeneratedComponent(string Id, string Property, string Code);
