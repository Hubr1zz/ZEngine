using System.Numerics;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>What the renderer needs from <see cref="TaaResources.Prepare"/> for one frame.</summary>
/// <param name="Active">TAA resolves this frame (taa.enabled = 1 and no debug view); false = jitter 0, frame index 0, pass-through.</param>
/// <param name="Jitter">Projection jitter in pixels.</param>
/// <param name="FrameIndex">TAA frame counter for the per-frame IGN offset.</param>
/// <param name="PrevViewProj">Unjittered view-projection of the previous frame (the current one without history).</param>
public readonly record struct TaaFrame(bool Active, Vector2 Jitter, uint FrameIndex, Matrix4x4 PrevViewProj);

/// <summary>
/// TAA state kept across frames: two RGBA16Float history textures at the target size (ping-pong: the resolve reads one
/// and writes the other, which becomes the next frame's history; both hold unsharpened results), the previous unjittered
/// view-projection and camera, the frame counter driving the Halton(2, 3) jitter (taa.jitter_samples) and the count n of
/// valid history frames. The history is dropped on resize, on a camera cut (same rule as the froxel history:
/// <see cref="FroxelResources.IsCut"/> with froxel.cut_distance) and whenever TAA is inactive. Writes the
/// <see cref="TaaUniforms"/> buffer every frame.
/// </summary>
public sealed unsafe class TaaResources : IDisposable
{
    public const WGPUTextureFormat Format = WGPUTextureFormat.RGBA16Float;

    /// <summary>n stops counting here (alpha has long reached 1 - taa.feedback).</summary>
    private const int MaxHistoryFrames = 1 << 20;

    private readonly GpuDevice _gpu;
    private readonly GpuTexture?[] _history = new GpuTexture?[2];
    private bool _historyValid;
    private int _historyFrames;
    private Matrix4x4 _prevViewProj;
    private CameraPose _prevCamera;
    private uint _frameIndex;

    public TaaResources(GpuDevice gpu)
    {
        _gpu = gpu;
        UniformBuffer = gpu.CreateBuffer("taa.uniforms", (ulong)sizeof(TaaUniforms), WGPU.WGPUBufferUsage_Uniform);
    }

    public WGPUBufferImpl* UniformBuffer { get; private set; }

    /// <summary>TAA resolves this frame (set by <see cref="Prepare"/>).</summary>
    public bool Active { get; private set; }

    /// <summary>History texture the resolve reads this frame; it writes 1 - <see cref="ReadIndex"/>.</summary>
    public int ReadIndex { get; private set; }

    public int WriteIndex => 1 - ReadIndex;

    /// <summary>Valid history frames n used by this frame's resolve (0 = current only).</summary>
    public int HistoryFrames { get; private set; }

    /// <summary>Increments whenever the history textures are replaced (bind groups that hold them must be rebuilt).</summary>
    public int Generation { get; private set; }

    /// <summary>History texture <paramref name="index"/>, or null before the first active frame.</summary>
    public GpuTexture? History(int index) => _history[index];

    /// <summary>
    /// Sets up this frame for an unjittered <paramref name="viewProj"/>: (re)allocates the history for the target size,
    /// detects camera cuts, picks the jitter and writes the uniforms. Inactive frames (taa.enabled = 0 or a debug view)
    /// get no jitter, frame index 0 and sharpen 0, so the Taa pass is an exact copy.
    /// </summary>
    public TaaFrame Prepare(int width, int height, RenderSettings settings, CameraPose camera, Matrix4x4 viewProj)
    {
        Active = settings.TaaEnabled && settings.TaaAllowedInView;
        if (!Active)
        {
            _historyValid = false;
            HistoryFrames = 0;
            _gpu.Write(UniformBuffer, new TaaUniforms { Feedback = settings.TaaFeedback, ClipGamma = settings.TaaClipGamma });
            return new TaaFrame(false, Vector2.Zero, 0, viewProj);
        }
        if (_history[0] == null || _history[0]!.Width != width || _history[0]!.Height != height)
            Allocate(width, height);
        if (_historyValid && FroxelResources.IsCut(_prevCamera, camera, settings.FroxelCutDistance))
            _historyValid = false;
        if (!_historyValid)
            _historyFrames = 0;
        var previous = viewProj;
        if (_historyValid)
            previous = _prevViewProj;
        HistoryFrames = _historyFrames;
        ReadIndex = 1 - ReadIndex;
        var frame = new TaaFrame(true, TaaMath.Jitter(_frameIndex, settings.TaaJitterSamples), _frameIndex, previous);
        _gpu.Write(UniformBuffer, new TaaUniforms { Feedback = settings.TaaFeedback, ClipGamma = settings.TaaClipGamma, Sharpen = settings.TaaSharpen, HistoryFrames = HistoryFrames });
        _prevViewProj = viewProj;
        _prevCamera = camera;
        _historyValid = true;
        _historyFrames = Math.Min(_historyFrames + 1, MaxHistoryFrames);
        _frameIndex++;
        return frame;
    }

    /// <summary>Drops the history: the next frame starts from the current image again.</summary>
    public void InvalidateHistory() => _historyValid = false;

    private void Allocate(int width, int height)
    {
        ReleaseTextures();
        var usage = WGPU.WGPUTextureUsage_RenderAttachment | WGPU.WGPUTextureUsage_TextureBinding;
        _history[0] = new GpuTexture(_gpu, "taa.history0", width, height, Format, usage);
        _history[1] = new GpuTexture(_gpu, "taa.history1", width, height, Format, usage);
        ReadIndex = 0;
        _historyValid = false;
        Generation++;
    }

    private void ReleaseTextures()
    {
        _history[0]?.Dispose();
        _history[1]?.Dispose();
        _history[0] = null;
        _history[1] = null;
    }

    public void Dispose()
    {
        ReleaseTextures();
        if (UniformBuffer != null)
            WGPU.BufferRelease(UniformBuffer);
        UniformBuffer = null;
    }
}
