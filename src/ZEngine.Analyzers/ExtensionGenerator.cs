using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace ZEngine.Analyzers;

/// <summary>
/// Collects the editor extensions of an assembly (docs/编辑器.md): <c>[Inspector]</c>, <c>[Panel]</c>, <c>[Overlay]</c>, <c>[MenuItem]</c>,
/// <c>[AssetItem]</c>, <c>IGizmo&lt;T&gt;</c> and <c>IAssetImporter</c>, into <c>GeneratedExtensions.Register(EditorExtensions)</c> in the root
/// namespace. Reports ZE0030 for one that cannot be registered.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ExtensionGenerator : IIncrementalGenerator
{
    public const string ExtensionId = "ZE0030";

    private const string Editor = "ZEngine.Editor.";

    private static readonly DiagnosticDescriptor _rule = new(ExtensionId, "Editor extension that cannot be registered", "'{0}' is not registered with the editor: {1}", "ZEngine", DiagnosticSeverity.Error, true);

    /// <summary>One line of <c>Register</c>, or the reason why there is none.</summary>
    private sealed record Found(string Name, string Code, string Problem, Location? Location);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var classes = context.SyntaxProvider.CreateSyntaxProvider(static (node, _) => node is ClassDeclarationSyntax { BaseList: not null } or ClassDeclarationSyntax { AttributeLists.Count: > 0 }, static (syntax, cancellation) => ReadClass(syntax, cancellation)).SelectMany(static (found, _) => found);
        var methods = context.SyntaxProvider.ForAttributeWithMetadataName(Editor + "MenuItemAttribute", static (node, _) => node is MethodDeclarationSyntax, static (attributed, _) => ReadMethod((IMethodSymbol)attributed.TargetSymbol, attributed.Attributes[0]));
        var items = context.SyntaxProvider.ForAttributeWithMetadataName(Editor + "AssetItemAttribute", static (node, _) => node is MethodDeclarationSyntax, static (attributed, _) => ReadItem((IMethodSymbol)attributed.TargetSymbol, attributed.Attributes[0]));
        var rootNamespace = context.AnalyzerConfigOptionsProvider.Select(static (options, _) => options.GlobalOptions.TryGetValue("build_property.RootNamespace", out var value) ? value : "");
        var assemblyName = context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName ?? "Module");
        var module = rootNamespace.Combine(assemblyName).Select(static (names, _) => names.Left.Length > 0 ? names.Left : names.Right);
        context.RegisterSourceOutput(classes.Collect().Combine(methods.Collect()).Combine(items.Collect()).Combine(module), static (output, input) => Generate(output, input.Left.Left.Left.AddRange(input.Left.Left.Right).AddRange(input.Left.Right), input.Right));
    }

    private static ImmutableArray<Found> ReadClass(GeneratorSyntaxContext context, CancellationToken cancellation)
    {
        if (context.SemanticModel.GetDeclaredSymbol(context.Node, cancellation) is not INamedTypeSymbol type)
            return ImmutableArray<Found>.Empty;
        var found = ImmutableArray.CreateBuilder<Found>();
        var name = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        foreach (var contract in type.AllInterfaces)
        {
            var definition = contract.OriginalDefinition.ToDisplayString();
            if (definition == Editor + "IGizmo<T>" && !type.IsAbstract)
                found.Add(Instance($"AddGizmo<{contract.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>(new {name}());"));
            else if (definition == Editor + "IAssetImporter" && !type.IsAbstract)
                found.Add(Instance($"AddImporter(new {name}());"));
        }
        foreach (var attribute in type.GetAttributes())
        {
            switch (attribute.AttributeClass?.ToDisplayString())
            {
                case Editor + "InspectorAttribute":
                    if (!type.AllInterfaces.Any(contract => contract.ToDisplayString() == Editor + "IInspector"))
                        found.Add(Problem("a class with [Inspector] must implement IInspector"));
                    else if (attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is INamedTypeSymbol component)
                        found.Add(Instance($"AddInspector(typeof({component.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}), new {name}());"));
                    break;
                case Editor + "PanelAttribute":
                    if (type.BaseType?.ToDisplayString() != Editor + "EditorPanel")
                        found.Add(Problem("a class with [Panel] must derive from EditorPanel"));
                    else
                        found.Add(Instance(PanelCall(attribute, name)));
                    break;
                case Editor + "OverlayAttribute":
                    if (type.BaseType?.ToDisplayString() != Editor + "EditorOverlay")
                        found.Add(Problem("a class with [Overlay] must derive from EditorOverlay"));
                    else
                        found.Add(Instance($"AddOverlay({Literal(attribute, 0)}, {Literal(attribute, 1)}, {(attribute.NamedArguments.FirstOrDefault(argument => argument.Key == "Open").Value.Value is true ? "true" : "false")}, new {name}());"));
                    break;
            }
        }
        // A partial class is seen once per part.
        if (type.DeclaringSyntaxReferences.Length > 1 && type.DeclaringSyntaxReferences[0].GetSyntax(cancellation) != context.Node)
            return ImmutableArray<Found>.Empty;
        return found.ToImmutable();

        Found Instance(string code)
        {
            if (type.IsAbstract || type.IsGenericType)
                return Problem("it must be neither abstract nor generic");
            if (!type.InstanceConstructors.Any(constructor => constructor.Parameters.Length == 0 && constructor.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal))
                return Problem("it needs a public or internal constructor without parameters");
            if (!IsVisible(type))
                return Problem("it must be public or internal, and so must the class around it");
            return new Found(name, code, "", null);
        }

        Found Problem(string reason) => new(name, "", reason, type.Locations.FirstOrDefault());
    }

    private static string PanelCall(AttributeData attribute, string name)
    {
        var side = attribute.NamedArguments.FirstOrDefault(argument => argument.Key == "Side").Value;
        var open = attribute.NamedArguments.FirstOrDefault(argument => argument.Key == "Open").Value;
        // The attribute's default is the right side.
        var place = side.IsNull ? "global::ZEngine.Tools.Kit.UiDockSide.Right" : $"(global::ZEngine.Tools.Kit.UiDockSide){side.Value}";
        var isOpen = open.Value is true ? "true" : "false";
        return $"AddPanel({Literal(attribute, 0)}, {Literal(attribute, 1)}, {place}, {isOpen}, new {name}());";
    }

    private static Found ReadMethod(IMethodSymbol method, AttributeData attribute)
    {
        var name = method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "." + method.Name;
        var fits = method is { IsStatic: true, ReturnsVoid: true, IsGenericMethod: false, Parameters.Length: 1 } && method.Parameters[0].Type.ToDisplayString() == Editor + "EditorContext";
        if (!fits)
            return new Found(name, "", "a method with [MenuItem] must be 'static void Name(EditorContext editor)'", method.Locations.FirstOrDefault());
        if (method.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal) || !IsVisible(method.ContainingType))
            return new Found(name, "", "it must be public or internal, and so must the class around it", method.Locations.FirstOrDefault());
        // A lambda looks the method up when it runs, so a hot reloaded body is used at once.
        return new Found(name, $"AddMenuItem({Literal(attribute, 0)}, static editor => {name}(editor));", "", null);
    }

    private static Found ReadItem(IMethodSymbol method, AttributeData attribute)
    {
        var name = method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "." + method.Name;
        var fits = method is { IsStatic: true, IsGenericMethod: false, Parameters.Length: 2, ReturnType.SpecialType: SpecialType.System_String } && method.Parameters[0].Type.ToDisplayString() == Editor + "SceneEdit" && method.Parameters[1].Type.ToDisplayString() == "System.Numerics.Matrix4x4";
        if (!fits)
            return new Found(name, "", "a method with [AssetItem] must be 'static string Name(SceneEdit edit, Matrix4x4 world)'", method.Locations.FirstOrDefault());
        if (method.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal) || !IsVisible(method.ContainingType))
            return new Found(name, "", "it must be public or internal, and so must the class around it", method.Locations.FirstOrDefault());
        var icon = attribute.NamedArguments.FirstOrDefault(argument => argument.Key == "Icon").Value;
        var clearance = attribute.NamedArguments.FirstOrDefault(argument => argument.Key == "Clearance").Value;
        var look = icon.IsNull ? "global::ZEngine.Tools.Kit.UiIcon.Cube" : $"(global::ZEngine.Tools.Kit.UiIcon){icon.Value}";
        var distance = clearance.Value is float value ? value.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : "0";
        return new Found(name, $"AddItem(new global::ZEngine.Editor.BuiltinItem({Literal(attribute, 0)}, {Literal(attribute, 1)}, {Literal(attribute, 2)}, {look}, static (edit, world) => {name}(edit, world), {distance}f));", "", null);
    }

    private static string Literal(AttributeData attribute, int index) => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(attribute.ConstructorArguments.Length > index ? attribute.ConstructorArguments[index].Value as string ?? "" : "", true);

    private static bool IsVisible(INamedTypeSymbol type)
    {
        for (var outer = type; outer != null; outer = outer.ContainingType)
        {
            if (outer.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
                return false;
        }
        return true;
    }

    private static void Generate(SourceProductionContext output, ImmutableArray<Found> found, string module)
    {
        if (found.Length == 0)
            return;
        foreach (var problem in found.Where(extension => extension.Problem.Length > 0))
            output.ReportDiagnostic(Diagnostic.Create(_rule, problem.Location, problem.Name.Replace("global::", ""), problem.Problem));
        var code = new StringBuilder();
        code.Append("// <auto-generated/>\n#nullable enable\n\nnamespace ").Append(module).Append(";\n\n");
        code.Append("/// <summary>Editor extensions of this assembly (generated from its gizmos, inspectors, panels, menu items and importers).</summary>\n");
        code.Append("public static class GeneratedExtensions\n{\n");
        code.Append("    /// <summary>Adds every extension of this assembly.</summary>\n");
        code.Append("    public static void Register(global::ZEngine.Editor.EditorExtensions extensions)\n    {\n");
        foreach (var extension in found.Where(extension => extension.Code.Length > 0).OrderBy(extension => extension.Name, System.StringComparer.Ordinal))
            code.Append("        extensions.").Append(extension.Code).Append('\n');
        code.Append("    }\n}\n");
        output.AddSource("GeneratedExtensions.g.cs", SourceText.From(code.ToString(), Encoding.UTF8));
    }
}
