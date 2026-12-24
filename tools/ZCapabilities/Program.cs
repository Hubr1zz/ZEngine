using ZEngine.Runtime;

/// <summary>Generates or verifies docs/generated/能力清单.md. Exit codes: 0 ok, 1 stale (--check), 3 error.</summary>
static class Program
{
    private const string Header = """
        # 能力清单

        > 由 `tools/gen-capabilities.ps1` 从代码生成，不要手改；合并冲突时重新生成。`tools/check.ps1` 会校验它与代码一致。
        >
        > 这里是引擎提供给游戏的东西：场景组件、接入接口、命令。游戏自己的组件不在内。这里没有的能力可能不支持，先查代码确认；已知不支持的和替代做法见 `docs/能力边界.md`，模块职责和接入位置见 `docs/架构地图.md`。
        """;

    private static int Main(string[] args) => GeneratedDocument.Run("capabilities", "docs/generated/能力清单.md", args, root =>
    {
        var components = new SceneHost(new NoGame(), root).Registry.Types;
        var lines = new List<string>(Header.ReplaceLineEndings("\n").Split('\n'));
        ComponentSection.Write(lines, components);
        InterfaceSection.Write(lines, root);
        CommandSection.Write(lines, root);
        return (string.Join('\n', lines) + "\n", $"{components.Count} components");
    });
}
