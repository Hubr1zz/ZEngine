namespace ZTestbed;

/// <summary>
/// The testbed's own content: test scenes, their parameter files and test sounds, in <c>testbed/assets</c>. A game's exe
/// does not see it; the testbed adds it to the content folders of a run after the game's own.
/// </summary>
internal static class TestContent
{
    /// <summary>The folder, relative to the repository.</summary>
    public const string Folder = "testbed/assets";

    /// <summary>The parameter file of a run that names none, relative to the repository.</summary>
    public const string DefaultParams = Folder + "/testbed.params";

    /// <summary>What the testbed adds to the content folders of a run.</summary>
    public static readonly string[] Folders = [Folder];

    /// <summary>The editor theme (<c>引擎内表现设计.md</c> 第 23 条) to hot reload; null without a repository (the built-in copy is used).</summary>
    public static string? ThemePath(string? root)
    {
        if (root == null)
            return null;
        var path = Path.Combine(root, "src", "ZEngine.Core", "Theme", "editor.theme");
        return File.Exists(path) ? path : null;
    }
}
