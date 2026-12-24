using System.Numerics;
using ZEngine.Render;
using ZEngine.Tools;
using ZEngine.Tools.Kit;
using ZEngine.WebGPU;

namespace ZEngine.Editor;

/// <summary>
/// A picture a panel draws with the GPU itself and shows with <see cref="Ui.Picture"/>; made by <see cref="EditorContext.CreatePicture"/>.
/// The panel owns it: a panel that is <see cref="IDisposable"/> is disposed with the editor and before a code hot reload replaces it.
/// </summary>
public sealed unsafe class EditorPicture : IDisposable
{
    private readonly ToolsHost _tools;
    private readonly string _label;
    private GpuTexture _texture;

    /// <summary>Records passes that draw over the cleared picture.</summary>
    public delegate void Painter(WGPUCommandEncoderImpl* encoder, GpuTexture picture);

    internal EditorPicture(GpuDevice gpu, ToolsHost tools, WGPUTextureFormat format, string label)
    {
        Gpu = gpu;
        Format = format;
        _tools = tools;
        _label = label;
        _texture = Create(1, 1);
        Image = tools.CreateView(_texture);
    }

    public GpuDevice Gpu { get; }

    /// <summary>What pipelines that draw into the picture need.</summary>
    public WGPUTextureFormat Format { get; }

    public UiImage Image { get; }

    /// <summary>In pixels.</summary>
    public Vector2 Size => new(_texture.Width, _texture.Height);

    /// <summary>Draws the picture anew, in its own submission; only needed when its content or size changes.</summary>
    public void Render(int width, int height, Vector4 background, Painter paint)
    {
        Resize(Math.Max(width, 1), Math.Max(height, 1));
        var encoder = WGPU.DeviceCreateCommandEncoder(Gpu.Device, null);
        GpuHelpers.EndPass(GpuHelpers.BeginPass(encoder, "editor.panel_picture"u8, [GpuHelpers.ClearAttachment(_texture.View, new WGPUColor { r = background.X, g = background.Y, b = background.Z, a = 1 })], null));
        paint(encoder, _texture);
        var commands = WGPU.CommandEncoderFinish(encoder, null);
        WGPU.CommandEncoderRelease(encoder);
        WGPU.QueueSubmit(Gpu.Queue, 1, &commands);
        WGPU.CommandBufferRelease(commands);
    }

    private void Resize(int width, int height)
    {
        if (width == _texture.Width && height == _texture.Height)
            return;
        var old = _texture;
        _texture = Create(width, height);
        _tools.Show(Image, _texture);
        old.Dispose();
    }

    private GpuTexture Create(int width, int height) => new(Gpu, _label, width, height, Format, WGPU.WGPUTextureUsage_RenderAttachment | WGPU.WGPUTextureUsage_TextureBinding);

    public void Dispose()
    {
        _tools.Hide(Image);
        _texture.Dispose();
    }
}
