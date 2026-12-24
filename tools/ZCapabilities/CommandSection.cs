using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>The usage texts the programs already have: every constant named <c>Usage</c>.</summary>
static class CommandSection
{
    private static readonly string[] _folders = ["src/ZEngine.Runtime", "testbed/ZTestbed"];

    public static void Write(List<string> lines, string root)
    {
        lines.Add("");
        lines.Add("## 命令");
        lines.Add("");
        lines.Add("各程序自带的用法文本。`tools/` 下的脚本见 `docs/generated/代码索引.md` 的“工具脚本”一节。");
        foreach (var file in _folders.SelectMany(folder => SourceFiles.Parse(root, folder)))
        {
            foreach (var variable in file.Root.DescendantNodes().OfType<VariableDeclaratorSyntax>().Where(variable => variable.Identifier.Text == "Usage"))
            {
                if (variable.Initializer?.Value is not LiteralExpressionSyntax literal)
                    throw new InvalidDataException($"{file.Path}: Usage is not a plain string literal");
                var type = variable.Ancestors().OfType<TypeDeclarationSyntax>().First();
                lines.Add("");
                lines.Add($"### {type.Identifier.Text}");
                lines.Add("");
                lines.Add($"{DocText.Summary(type) ?? "（没有注释）"}（`{file.Path}`）");
                lines.Add("");
                lines.Add("```text");
                lines.AddRange(literal.Token.ValueText.ReplaceLineEndings("\n").Split('\n'));
                lines.Add("```");
            }
        }
    }
}
