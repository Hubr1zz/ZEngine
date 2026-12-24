/// <summary>Renders a <see cref="CodeIndex"/> as the Markdown text of docs/generated/代码索引.md.</summary>
static class IndexRenderer
{
    private const string Header = """
        # 代码索引

        > 由 `tools/gen-index.ps1` 从源码生成，不要手改。`tools/check.ps1` 会校验它与代码一致。模块职责、依赖规则和数据流见 `docs/架构地图.md`。
        >
        > 每个类型后是 `<summary>` 的第一句；“其他成员”是没有注释的 public/internal/protected 成员。按文件路径和符号名定位，没有行号。

        ## 项目

        | 项目 | 目录 | 引用项目 | 包 |
        |---|---|---|---|
        """;

    public static string Render(CodeIndex index)
    {
        var lines = new List<string>(Header.ReplaceLineEndings("\n").Split('\n'));
        foreach (var project in index.Projects)
            lines.Add($"| {project.Name} | `{project.Directory}` | {List(project.References)} | {List(project.Packages)} |");
        lines.Add("");
        foreach (var project in index.Projects)
            WriteProject(lines, project, index);
        lines.Add("## 工具脚本");
        lines.Add("");
        foreach (var tool in index.Tools)
            lines.Add($"- `{tool.Path}`{Suffix(tool.Description)}");
        return string.Join('\n', lines) + "\n";
    }

    private static void WriteProject(List<string> lines, ProjectEntry project, CodeIndex index)
    {
        if (project.Files.Count == 0 && project.GeneratedDirectories.Count == 0 && project.ShaderFiles.Count == 0)
            return;
        lines.Add($"## {project.Name}");
        lines.Add("");
        foreach (var generated in project.GeneratedDirectories)
            lines.Add($"- `{generated.Path}/`：{generated.FileCount} 个生成文件，未索引");
        if (project.GeneratedDirectories.Count > 0)
            lines.Add("");
        foreach (var file in project.Files)
            WriteFile(lines, file);
        if (project.ShaderFiles.Count == 0)
            return;
        lines.Add("### 着色器");
        lines.Add("");
        foreach (var shader in project.ShaderFiles)
            lines.Add($"- `{shader.Path}`{Suffix(shader.Description)}；引用于：{ShaderReferences(index, shader)}");
        lines.Add("");
    }

    private static string ShaderReferences(CodeIndex index, ShaderFile shader)
    {
        var name = Path.GetFileName(shader.Path);
        var files = index.Projects.SelectMany(project => project.Files).Where(file => file.Shaders.Contains(name)).Select(file => file.Path).Order(StringComparer.Ordinal).ToList();
        return files.Count == 0 ? "—" : Quote(files);
    }

    private static void WriteFile(List<string> lines, FileEntry file)
    {
        lines.Add($"### `{file.Path}`");
        lines.Add("");
        if (file.Types.Count == 0 && file.Shaders.Count == 0)
            lines.Add("- （无类型）");
        foreach (var type in file.Types)
            WriteType(lines, type, 0);
        if (file.Shaders.Count > 0)
            lines.Add($"- 着色器：{Quote(file.Shaders)}");
        lines.Add("");
    }

    private static void WriteType(List<string> lines, TypeEntry type, int depth)
    {
        var indent = new string(' ', depth * 2);
        var child = indent + "  - ";
        lines.Add($"{indent}- `{type.Signature}`{Suffix(type.Summary)}");
        if (type.EnumValues is not null)
            lines.Add($"{child}值：{type.EnumValues}");
        foreach (var member in type.Members.Where(member => member.Summary is not null))
            lines.Add($"{child}`{member.Display}`{Suffix(member.Summary)}");
        var undocumented = type.Members.Where(member => member.Summary is null).Select(member => member.Display).Distinct().ToList();
        if (undocumented.Count > 0)
            lines.Add($"{child}其他成员：{Quote(undocumented)}");
        if (type.Tests.Count > 0)
            lines.Add($"{child}测试：{Quote(type.Tests)}");
        foreach (var nested in type.Nested)
            WriteType(lines, nested, depth + 1);
    }

    private static string Suffix(string? text) => text is null ? "" : " — " + text;

    private static string List(List<string> values) => values.Count == 0 ? "—" : string.Join(", ", values);

    private static string Quote(IEnumerable<string> values) => string.Join(", ", values.Select(value => $"`{value}`"));
}
