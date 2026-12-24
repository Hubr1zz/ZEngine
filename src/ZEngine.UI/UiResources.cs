namespace ZEngine.UI;

/// <summary>Screens, style and shaders compiled into the assembly.</summary>
internal static class UiResources
{
    private const string ScreenPrefix = "ZEngine.UI.Screens.";

    public static bool Has(string file) => typeof(UiResources).Assembly.GetManifestResourceInfo(ScreenPrefix + file) != null;

    /// <summary>Text of a built-in <c>.ui</c> or <c>.style</c> file.</summary>
    public static string Read(string file) => ReadText(ScreenPrefix + file);

    public static string ReadShader(string file) => ReadText("ZEngine.UI.Shaders." + file);

    private static string ReadText(string resource)
    {
        using var stream = typeof(UiResources).Assembly.GetManifestResourceStream(resource) ?? throw new FileNotFoundException($"embedded file '{resource}' not found");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
