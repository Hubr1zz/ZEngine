using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>The interfaces a game implements to connect to the engine, with their members and summaries.</summary>
static class InterfaceSection
{
    private const string Folder = "src/ZEngine.Simulation";

    private static readonly string[] _names = ["IGame", "IWorldModule", "ICreatureDriver"];

    public static void Write(List<string> lines, string root)
    {
        var found = SourceFiles.Parse(root, Folder).SelectMany(file => file.Root.DescendantNodes().OfType<InterfaceDeclarationSyntax>().Select(type => (file.Path, Type: type))).Where(item => _names.Contains(item.Type.Identifier.Text)).ToDictionary(item => item.Type.Identifier.Text);
        lines.Add("");
        lines.Add("## 接入接口");
        lines.Add("");
        lines.Add("游戏实现这几个接口接进引擎。标“可省”的成员有默认实现。");
        foreach (var name in _names)
        {
            if (!found.TryGetValue(name, out var item))
                throw new InvalidDataException($"interface {name} not found in {Folder}; update {nameof(InterfaceSection)}");
            lines.Add("");
            lines.Add($"### {name}");
            lines.Add("");
            lines.Add($"{DocText.FullSummary(item.Type) ?? "（没有注释）"}（`{item.Path}`）");
            lines.Add("");
            foreach (var member in item.Type.Members)
                lines.Add($"- `{Signature(member)}`{(IsOptional(member) ? "（可省）" : "")}{(DocText.FullSummary(member) is { } summary ? " — " + summary : "")}");
        }
    }

    private static string Signature(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax method => Whitespace.Collapse($"{method.ReturnType} {method.Identifier.Text}{method.TypeParameterList}{method.ParameterList}"),
        PropertyDeclarationSyntax property => Whitespace.Collapse($"{property.Type} {property.Identifier.Text}"),
        _ => throw new InvalidDataException($"interface member of an unknown kind: {member.Kind()}; update {nameof(InterfaceSection)}"),
    };

    private static bool IsOptional(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax method => method.Body is not null || method.ExpressionBody is not null,
        PropertyDeclarationSyntax property => property.ExpressionBody is not null,
        _ => false,
    };
}
