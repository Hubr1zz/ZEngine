using Hexa.NET.ImGui;
using ZEngine.Tools.Kit;

namespace ZEngine.Tools;

/// <summary>Creates the tools' ImGui context: no imgui.ini (P1: no hidden tool state), system fonts; the look comes from <see cref="ThemeStyle"/>.</summary>
internal static class ImGuiSetup
{
    /// <summary>Creates and makes current a context whose texts and sizes follow <paramref name="theme"/> at <paramref name="scale"/>.</summary>
    public static unsafe ImGuiContextPtr CreateContext(UiTheme theme, float scale, TextWriter log, out Ui ui)
    {
        var context = ImGui.CreateContext();
        ImGui.SetCurrentContext(context);
        var io = ImGui.GetIO();
        io.IniFilename = null;
        io.LogFilename = null;
        io.BackendFlags |= ImGuiBackendFlags.RendererHasTextures | ImGuiBackendFlags.RendererHasVtxOffset;
        ui = new Ui(theme, UiFonts.Load(theme.FontBody, log), scale);
        return context;
    }
}
