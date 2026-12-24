using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>Draws the overlays the person switched on in the 窗口 menu, also during play. Knows no window, so tests can run its frames.</summary>
internal sealed class OverlayLayer(EditorContext editor, EditorLocalState local)
{
    private readonly OverlayContext _context = new();

    /// <summary>One that throws is not asked again until the extensions are loaded anew.</summary>
    public void Draw(Ui ui, List<EditorExtensions.Overlay> overlays)
    {
        _context.BeginFrame(ui, editor.Camera);
        foreach (var overlay in overlays)
        {
            if (overlay.Broken || !local.IsOpen(overlay.OpenKey))
                continue;
            try
            {
                overlay.Content.Draw(editor, _context);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                overlay.Broken = true;
                editor.Say($"叠加“{overlay.Title}”出错，先不画它：{e.Message}", isProblem: true);
            }
        }
    }
}
