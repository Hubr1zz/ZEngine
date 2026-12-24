/// <summary>Generates or verifies docs/generated/代码索引.md. Exit codes: 0 ok, 1 stale (--check), 3 error.</summary>
static class Program
{
    private static int Main(string[] args) => GeneratedDocument.Run("index", "docs/generated/代码索引.md", args, root =>
    {
        var index = ProjectLoader.Load(root);
        return (IndexRenderer.Render(index), $"{index.FileCount} files, {index.TypeCount} types");
    });
}
