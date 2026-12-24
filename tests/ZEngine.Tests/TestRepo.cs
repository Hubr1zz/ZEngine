namespace ZEngine.Tests;

/// <summary>The repository root (the folder holding ZEngine.slnx), for tests that read committed assets.</summary>
internal static class TestRepo
{
    public static string Root { get; } = Find();

    private static string Find()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "ZEngine.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("ZEngine.slnx not found above the test output");
    }
}
