using System.Numerics;
using ZEngine.Render;
using ZEngine.Tools;
using ZEngine.Tools.Kit;
using ZEngine.WebGPU;

namespace ZEngine.Editor;

/// <summary>
/// What the renderer draws into while the editor is open: a texture as large as the viewport panel. After the scene it adds
/// the ground grid and the selection outline, then draws the panels, the viewport's picture among them, into the window.
/// </summary>
public sealed unsafe class EditorSurface : RenderTarget, IFrameOverlay
{
    private const float OutlinePoints = 2f;

    private readonly GpuDevice _gpu;
    private readonly RenderTarget _window;
    private readonly ToolsHost _tools;
    private GpuTexture _picture;

    public EditorSurface(GpuDevice gpu, RenderTarget window, ToolsHost tools)
    {
        _gpu = gpu;
        _window = window;
        _tools = tools;
        Format = window.Format;
        CanReadBack = true;
        Outline = new OutlinePass(gpu, Format);
        Grid = new GridPass(gpu, Format);
        _picture = CreatePicture(window.Width, window.Height);
        Image = tools.CreateView(_picture);
    }

    /// <summary>The picture for the viewport panel.</summary>
    public UiImage Image { get; }

    internal OutlinePass Outline { get; }

    internal GridPass Grid { get; }

    /// <summary>Where the picture is taken from.</summary>
    internal Vector3 CameraPosition { get; set; }

    /// <summary>Colors of the grid: lines, X axis, Z axis.</summary>
    internal (Vector4 Line, Vector4 X, Vector4 Z) GridStyle { get; set; }

    /// <summary>Camera of the frame being drawn, for the outline.</summary>
    internal Matrix4x4 ViewProjection { get; set; }

    /// <summary>The renderer of the frame being drawn; its meshes are outlined.</summary>
    internal Renderer? Renderer { get; set; }

    /// <summary>Outline colors (active object first) and the display scale.</summary>
    internal (Vector4 Active, Vector4 Selected, float Scale) OutlineStyle { get; set; } = (Vector4.One, Vector4.One, 1f);

    /// <summary>Follows the size of the viewport panel; call after the UI of the frame was built.</summary>
    public override void Resize(int width, int height)
    {
        width = Math.Max(width, 1);
        height = Math.Max(height, 1);
        if (width == Width && height == Height)
            return;
        var old = _picture;
        _picture = CreatePicture(width, height);
        _tools.Show(Image, _picture);
        old.Dispose();
    }

    private GpuTexture CreatePicture(int width, int height)
    {
        Width = width;
        Height = height;
        Outline.Resize(width, height);
        return new GpuTexture(_gpu, "editor.picture", width, height, Format, WGPU.WGPUTextureUsage_RenderAttachment | WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopySrc);
    }

    public override bool Acquire()
    {
        if (!_window.Acquire())
            return false;
        CurrentTexture = _picture.Texture;
        CurrentView = _picture.View;
        return true;
    }

    public void Encode(WGPUCommandEncoderImpl* encoder, RenderTarget target)
    {
        var (active, selected, scale) = OutlineStyle;
        if (Renderer != null)
        {
            Grid.Encode(encoder, _picture.View, Renderer.SceneDepth, ViewProjection, CameraPosition, GridStyle.Line, GridStyle.X, GridStyle.Z);
            Outline.Encode(encoder, _picture.View, Renderer.MeshPool, Renderer.MeshRanges, ViewProjection, selected, active, OutlinePoints * scale);
        }
        GpuHelpers.EndPass(GpuHelpers.BeginPass(encoder, "editor.clear"u8, [GpuHelpers.ClearAttachment(_window.CurrentView, new WGPUColor { a = 1 })], null));
        _tools.Overlay.Encode(encoder, _window);
    }

    public override void EndFrame()
    {
        _window.EndFrame();
        CurrentTexture = null;
        CurrentView = null;
    }

    public override void Dispose()
    {
        _picture.Dispose();
        Outline.Dispose();
        Grid.Dispose();
    }
}
