using ZEngine.Core;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.UI;
using ZEngine.WebGPU;

namespace ZEngine.Runtime;

/// <summary>The UI of a game in a run: where its screens come from, its fonts and pictures, and the renderer that draws it.</summary>
public sealed class GameUi : IDisposable
{
    private readonly UiFonts _fonts;

    /// <param name="folder">Where the game's own screens are; null for <c>ui</c> in the game's asset folder.</param>
    /// <param name="told">Told after an edited file was read again: its path and the error, or null.</param>
    public GameUi(GpuDevice gpu, WGPUTextureFormat format, IGame game, string? root, UiSettings settings, UiFolder? folder, Action<string, string?> told)
    {
        _fonts = new UiFonts(root, Console.Out);
        var images = new UiImages(root, Console.Out);
        System = new UiSystem(new UiScreens(folder ?? UiFolder.Of(root, game.AssetRoot + "/ui"), UiFolder.Engine(root), settings, told), _fonts, images.SizeOf);
        Renderer = new UiRenderer(gpu, format, _fonts, images) { Source = System };
    }

    public UiSystem System { get; }

    public UiRenderer Renderer { get; }

    public void Dispose()
    {
        Renderer.Dispose();
        _fonts.Dispose();
    }
}
