using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>Syntax-only extraction of types, visible members, tests and shader references from one C# file.</summary>
static class SourceScanner
{
    private const int MaxEnumValues = 20;

    private static readonly CSharpParseOptions _parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview).WithDocumentationMode(DocumentationMode.Parse);
    private static readonly HashSet<string> _testAttributes = ["Fact", "Theory", "FactAttribute", "TheoryAttribute"];

    public static FileEntry Scan(string relativePath, string text)
    {
        var root = CSharpSyntaxTree.ParseText(text, _parseOptions).GetCompilationUnitRoot();
        var types = new List<TypeEntry>();
        CollectTypes(root.Members, "", types);
        var shaders = root.DescendantNodes().OfType<LiteralExpressionSyntax>().Where(literal => literal.IsKind(SyntaxKind.StringLiteralExpression)).Select(literal => literal.Token.ValueText).Where(value => value.EndsWith(".wgsl", StringComparison.Ordinal)).Distinct().Order(StringComparer.Ordinal).ToList();
        return new FileEntry(relativePath, types, shaders);
    }

    private static void CollectTypes(SyntaxList<MemberDeclarationSyntax> members, string prefix, List<TypeEntry> into)
    {
        foreach (var member in members)
            switch (member)
            {
                case BaseNamespaceDeclarationSyntax space:
                    CollectTypes(space.Members, prefix, into);
                    break;
                case BaseTypeDeclarationSyntax type:
                    into.Add(BuildType(type, prefix));
                    break;
                case DelegateDeclarationSyntax delegateType:
                    into.Add(BuildDelegate(delegateType, prefix));
                    break;
            }
    }

    private static TypeEntry BuildDelegate(DelegateDeclarationSyntax type, string prefix)
    {
        var name = prefix + type.Identifier.Text + Render(type.TypeParameterList);
        return new TypeEntry(Join(Modifiers(type.Modifiers), "delegate", Render(type.ReturnType), $"{name}({ParameterTypes(type.ParameterList)})"), DocText.Summary(type));
    }

    private static TypeEntry BuildType(BaseTypeDeclarationSyntax type, string prefix)
    {
        // Positional records and primary constructors keep their parameter list: for records those are the properties.
        var declared = type as TypeDeclarationSyntax;
        var name = prefix + type.Identifier.Text + Render(declared?.TypeParameterList) + Render(declared?.ParameterList);
        var baseList = type.BaseList is null ? "" : " : " + string.Join(", ", type.BaseList.Types.Select(baseType => Render(baseType.Type)));
        var signature = Join(Modifiers(type.Modifiers), Keyword(type), name + baseList);
        if (type is EnumDeclarationSyntax enumeration)
            return new TypeEntry(signature, DocText.Summary(type)) { EnumValues = EnumValues(enumeration) };
        var entry = new TypeEntry(signature, DocText.Summary(type));
        if (type is not TypeDeclarationSyntax declaration)
            return entry;
        var inInterface = type is InterfaceDeclarationSyntax;
        foreach (var member in declaration.Members)
        {
            if (member is BaseTypeDeclarationSyntax nestedType)
                entry.Nested.Add(BuildType(nestedType, $"{prefix}{type.Identifier.Text}."));
            else if (member is DelegateDeclarationSyntax nestedDelegate)
                entry.Nested.Add(BuildDelegate(nestedDelegate, $"{prefix}{type.Identifier.Text}."));
            else
                AddMember(entry, member, inInterface);
        }
        return entry;
    }

    private static string? EnumValues(EnumDeclarationSyntax enumeration)
    {
        var names = enumeration.Members.Select(member => member.Identifier.Text).ToList();
        if (names.Count == 0)
            return null;
        var values = string.Join(", ", names.Take(MaxEnumValues));
        if (names.Count <= MaxEnumValues)
            return values;
        return $"{values}, …(+{names.Count - MaxEnumValues})";
    }

    private static string Keyword(BaseTypeDeclarationSyntax type) => type switch
    {
        ClassDeclarationSyntax => "class",
        StructDeclarationSyntax => "struct",
        InterfaceDeclarationSyntax => "interface",
        EnumDeclarationSyntax => "enum",
        RecordDeclarationSyntax record when record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) => "record struct",
        _ => "record"
    };

    private static void AddMember(TypeEntry entry, MemberDeclarationSyntax member, bool inInterface)
    {
        if (member is MethodDeclarationSyntax method && IsTest(method))
        {
            entry.Tests.Add(method.Identifier.Text);
            return;
        }
        if (!IsVisible(member.Modifiers, inInterface))
            return;
        var summary = DocText.Summary(member);
        foreach (var display in Displays(member))
            entry.Members.Add(new MemberEntry(display, summary));
    }

    private static IEnumerable<string> Displays(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax method => [$"{method.Identifier.Text}{Render(method.TypeParameterList)}({ParameterTypes(method.ParameterList)})"],
        ConstructorDeclarationSyntax constructor => [$"{constructor.Identifier.Text}({ParameterTypes(constructor.ParameterList)})"],
        PropertyDeclarationSyntax property => [property.Identifier.Text],
        IndexerDeclarationSyntax indexer => [$"this[{ParameterTypes(indexer.ParameterList)}]"],
        FieldDeclarationSyntax field => field.Declaration.Variables.Select(variable => variable.Identifier.Text),
        EventFieldDeclarationSyntax eventField => eventField.Declaration.Variables.Select(variable => variable.Identifier.Text),
        EventDeclarationSyntax eventDeclaration => [eventDeclaration.Identifier.Text],
        _ => []
    };

    private static bool IsVisible(SyntaxTokenList modifiers, bool inInterface)
    {
        if (inInterface)
            return true;
        if (modifiers.Any(SyntaxKind.PrivateKeyword))
            return false;
        return modifiers.Any(SyntaxKind.PublicKeyword) || modifiers.Any(SyntaxKind.InternalKeyword) || modifiers.Any(SyntaxKind.ProtectedKeyword);
    }

    private static bool IsTest(MethodDeclarationSyntax method) => method.AttributeLists.SelectMany(list => list.Attributes).Any(attribute => _testAttributes.Contains(SimpleName(attribute.Name)));

    private static string SimpleName(NameSyntax name) => name switch
    {
        QualifiedNameSyntax qualified => qualified.Right.Identifier.Text,
        AliasQualifiedNameSyntax aliased => aliased.Name.Identifier.Text,
        SimpleNameSyntax simple => simple.Identifier.Text,
        _ => ""
    };

    private static string ParameterTypes(BaseParameterListSyntax list) => string.Join(", ", list.Parameters.Select(parameter => Join(Modifiers(parameter.Modifiers), Render(parameter.Type))));

    private static string Modifiers(SyntaxTokenList modifiers) => string.Join(' ', modifiers.Select(modifier => modifier.Text));

    private static string Render(SyntaxNode? node) => node is null ? "" : Whitespace.Collapse(node.ToString());

    private static string Join(params string[] parts) => string.Join(' ', parts.Where(part => part.Length > 0));
}
