using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>Final image destination of a frame: a window swap chain or an offscreen texture.</summary>
public abstract unsafe class RenderTarget : IDisposable
{
    public int Width { get; protected set; }

    public int Height { get; protected set; }

    public WGPUTextureFormat Format { get; protected set; }

    /// <summary>Texture of the frame being rendered (valid between <see cref="Acquire"/> and <see cref="EndFrame"/>).</summary>
    public WGPUTextureImpl* CurrentTexture { get; protected set; }

    public WGPUTextureViewImpl* CurrentView { get; protected set; }

    /// <summary>True when <see cref="CurrentTexture"/> can be copied to a buffer (screenshots).</summary>
    public bool CanReadBack { get; protected set; }

    public bool IsBgra => Format == WGPUTextureFormat.BGRA8Unorm || Format == WGPUTextureFormat.BGRA8UnormSrgb;

    /// <summary>New size in pixels; call between frames.</summary>
    public abstract void Resize(int width, int height);

    /// <summary>Prepares the frame texture; false means skip this frame (e.g. swap chain outdated).</summary>
    public abstract bool Acquire();

    /// <summary>Presents (window) and releases per-frame handles. Called after queue submit.</summary>
    public abstract void EndFrame();

    public abstract void Dispose();
}
