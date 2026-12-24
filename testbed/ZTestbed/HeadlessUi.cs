using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Simulation;
using ZEngine.UI;
using ZEngine.WebGPU;

namespace ZTestbed;

/// <summary>--headless --ui: one screen over the frame, laid out once; its rectangles go to <c>ui_rects.txt</c>.</summary>
internal sealed unsafe class HeadlessUi : IFrameUi, IDisposable
{
    private readonly GameUi _ui;

    public HeadlessUi(GpuDevice gpu, WGPUTextureFormat format, Options options, IGame game, string? root)
    {
        var name = options.Ui!;
        UiFolder? folder = null;
        if (name.EndsWith(UiDocument.Extension, StringComparison.Ordinal))
        {
            folder = new UiFolder(Path.GetDirectoryName(Path.GetFullPath(name))!, Path.GetDirectoryName(name)!.Replace('\\', '/'));
            name = Path.GetFileNameWithoutExtension(name);
        }
        _ui = new GameUi(gpu, format, game, root, PlayerSettings.Create(), folder, (_, _) => { });
        var screen = _ui.System.Screens.Open(name);
        _ui.System.Show(screen, options.Width, options.Height, options.UiScale);
        var path = Path.Combine(Path.GetFullPath(options.Out!), "ui_rects.txt");
        File.WriteAllText(path, screen.DescribeRects());
        Console.WriteLine($"ui: {options.Ui} -> {path}");
    }

    public bool IsVisible => true;

    public void Encode(WGPUCommandEncoderImpl* encoder, RenderTarget target, WGPUPassTimestampWrites* timestamps) => _ui.Renderer.Encode(encoder, target, timestamps);

    public void Dispose() => _ui.Dispose();
}
