using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Render;
using ZEngine.WebGPU;

namespace ZEngine.UI;

/// <summary>
/// Draws a <see cref="UiSystem"/> into the finished frame: one pass, one pipeline, one instanced quad per box or glyph.
/// The quads stay in their buffer while nothing changes; a frame then only records the draw calls. Attach it as
/// <see cref="Renderer.GameUi"/>, or draw into any texture with <see cref="Draw"/> (editor preview, tests). The atlas of
/// the fonts belongs to one renderer: two renderers need two <see cref="UiFonts"/>.
/// </summary>
public sealed unsafe class UiRenderer : IFrameUi, IDisposable
{
    private const ulong FirstBufferBytes = 64 * 1024;

    private readonly GpuDevice _gpu;
    private readonly UiFonts _fonts;
    private readonly UiImages _images;
    private readonly UiPainter _painter;
    private readonly UiDrawList _list = new();
    private readonly Dictionary<string, (GpuTexture Texture, nint Group)> _pictures = new(StringComparer.Ordinal);
    private readonly float _gamma;
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _commonLayout;
    private WGPUBindGroupLayoutImpl* _pictureLayout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPURenderPipelineImpl* _pipeline;
    private WGPUSamplerImpl* _sampler;
    private WGPUBufferImpl* _uniforms;
    private WGPUBufferImpl* _quads;
    private ulong _capacity;
    private WGPUBindGroupImpl* _common;
    private GpuTexture? _atlas;
    private UiSystem? _drawn;
    private int _version;
    private Vector2 _size;

    [StructLayout(LayoutKind.Sequential)]
    private struct Uniforms
    {
        public Vector2 Size;
        public float Gamma;
        public float Pad;
    }

    /// <param name="targetFormat">Format of what it draws into.</param>
    public UiRenderer(GpuDevice gpu, WGPUTextureFormat targetFormat, UiFonts fonts, UiImages images)
    {
        _gpu = gpu;
        _fonts = fonts;
        _images = images;
        _painter = new UiPainter(fonts, images);
        _gamma = targetFormat is WGPUTextureFormat.BGRA8UnormSrgb or WGPUTextureFormat.RGBA8UnormSrgb ? 2.2f : 1f;
        _shader = gpu.CreateShader("ui", UiResources.ReadShader("ui.wgsl"));
        _commonLayout = GpuHelpers.CreateBindGroupLayout(gpu, "ui.common", [GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Vertex | WGPU.WGPUShaderStage_Fragment, WGPUBufferBindingType.Uniform), GpuHelpers.SamplerLayout(1, WGPU.WGPUShaderStage_Fragment), GpuHelpers.TextureLayout(2, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.Float)]);
        _pictureLayout = GpuHelpers.CreateBindGroupLayout(gpu, "ui.picture", [GpuHelpers.TextureLayout(0, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.Float)]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "ui", [(nint)_commonLayout, (nint)_pictureLayout]);
        _pipeline = CreatePipeline(targetFormat);
        _sampler = GpuHelpers.CreateSampler(gpu, "ui"u8, WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest);
        _uniforms = gpu.CreateBuffer("ui.uniforms", (ulong)sizeof(Uniforms), WGPU.WGPUBufferUsage_Uniform);
        // Bound where a run needs no picture.
        Upload("", new UiImages.Picture(1, 1, [255, 255, 255, 255]));
    }

    /// <summary>What <see cref="Encode"/> draws; nothing while null.</summary>
    public UiSystem? Source { get; set; }

    /// <summary>Managed bytes the last <see cref="Draw"/> allocated.</summary>
    public long LastAllocation { get; private set; }

    public bool IsVisible => Source is { } system && (system.IsOpen || system.Notice.Length > 0);

    public void Encode(WGPUCommandEncoderImpl* encoder, RenderTarget target, WGPUPassTimestampWrites* timestamps)
    {
        if (Source != null)
            Draw(encoder, target.CurrentView, target.Width, target.Height, Source, timestamps);
    }

    /// <summary>Records the pass over a target that already holds a picture.</summary>
    public void Draw(WGPUCommandEncoderImpl* encoder, WGPUTextureViewImpl* view, int width, int height, UiSystem system, WGPUPassTimestampWrites* timestamps = null)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        if (_drawn != system || _version != system.Version)
        {
            (_drawn, _version) = (system, system.Version);
            _painter.Paint(system, _list);
            UploadAtlas();
            UploadQuads();
        }
        if (_size != new Vector2(width, height))
        {
            _size = new Vector2(width, height);
            _gpu.Write(_uniforms, new Uniforms { Size = _size, Gamma = _gamma });
        }
        Record(encoder, view, timestamps);
        LastAllocation = GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private void Record(WGPUCommandEncoderImpl* encoder, WGPUTextureViewImpl* view, WGPUPassTimestampWrites* timestamps)
    {
        var runs = _list.Runs;
        if (runs.Count == 0)
            return;
        var attachment = new WGPURenderPassColorAttachment { view = view, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store };
        var pass = GpuHelpers.BeginPass(encoder, "ui"u8, new ReadOnlySpan<WGPURenderPassColorAttachment>(&attachment, 1), null, timestamps);
        WGPU.RenderPassEncoderSetPipeline(pass, _pipeline);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, _common, 0, null);
        WGPU.RenderPassEncoderSetVertexBuffer(pass, 0, _quads, 0, (ulong)(_list.Quads.Length * sizeof(UiQuad)));
        var first = 0;
        foreach (var (picture, end) in runs)
        {
            if (!_pictures.TryGetValue(picture, out var entry))
                entry = _pictures[""];
            WGPU.RenderPassEncoderSetBindGroup(pass, 1, (WGPUBindGroupImpl*)entry.Group, 0, null);
            WGPU.RenderPassEncoderDraw(pass, 6, (uint)(end - first), 0, (uint)first);
            first = end;
        }
        GpuHelpers.EndPass(pass);
    }

    private void UploadQuads()
    {
        foreach (var (picture, _) in _list.Runs)
        {
            if (!_pictures.ContainsKey(picture) && _images.Find(picture) is { } found)
                Upload(picture, found);
        }
        var quads = _list.Quads;
        if (quads.Length == 0)
            return;
        var bytes = (ulong)(quads.Length * sizeof(UiQuad));
        if (bytes > _capacity)
        {
            if (_quads != null)
                WGPU.BufferRelease(_quads);
            _capacity = Math.Max(_capacity, FirstBufferBytes);
            while (_capacity < bytes)
                _capacity *= 2;
            _quads = _gpu.CreateBuffer("ui.quads", _capacity, WGPU.WGPUBufferUsage_Vertex);
        }
        _gpu.Write(_quads, 0, quads);
    }

    private void Upload(string name, UiImages.Picture picture)
    {
        var texture = new GpuTexture(_gpu, "ui.picture", picture.Width, picture.Height, WGPUTextureFormat.RGBA8Unorm, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopyDst);
        texture.Upload(_gpu, 0, 0, picture.Rgba, picture.Width, picture.Height);
        _pictures[name] = (texture, (nint)GpuHelpers.CreateBindGroup(_gpu, "ui.picture", _pictureLayout, [GpuHelpers.TextureEntry(0, texture.View)]));
    }

    private void UploadAtlas()
    {
        var size = _fonts.AtlasSize;
        var changed = _fonts.TakeChanged(out var first, out var rows);
        if (_atlas == null || _atlas.Width != size)
        {
            _atlas?.Dispose();
            _atlas = new GpuTexture(_gpu, "ui.glyphs", size, size, WGPUTextureFormat.R8Unorm, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopyDst);
            if (_common != null)
                WGPU.BindGroupRelease(_common);
            _common = GpuHelpers.CreateBindGroup(_gpu, "ui.common", _commonLayout, [GpuHelpers.BufferEntry(0, _uniforms, (ulong)sizeof(Uniforms)), GpuHelpers.SamplerEntry(1, _sampler), GpuHelpers.TextureEntry(2, _atlas.View)]);
            (changed, first, rows) = (true, 0, size);
        }
        if (!changed)
            return;
        var destination = new WGPUTexelCopyTextureInfo { texture = _atlas.Texture, origin = new WGPUOrigin3D { y = (uint)first }, aspect = WGPUTextureAspect.All };
        var layout = new WGPUTexelCopyBufferLayout { bytesPerRow = (uint)size, rowsPerImage = (uint)rows };
        var extent = new WGPUExtent3D { width = (uint)size, height = (uint)rows, depthOrArrayLayers = 1 };
        fixed (byte* pixels = _fonts.Pixels)
            WGPU.QueueWriteTexture(_gpu.Queue, &destination, pixels + first * size, (nuint)(rows * size), &layout, &extent);
    }

    private WGPURenderPipelineImpl* CreatePipeline(WGPUTextureFormat targetFormat)
    {
        var attributes = stackalloc WGPUVertexAttribute[6];
        for (var i = 0; i < 6; i++)
            attributes[i] = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32x4, offset = (ulong)(i * sizeof(Vector4)), shaderLocation = (uint)i };
        var vertexLayout = new WGPUVertexBufferLayout { stepMode = WGPUVertexStepMode.Instance, arrayStride = (ulong)sizeof(UiQuad), attributeCount = 6, attributes = attributes };
        var blend = new WGPUBlendState
        {
            color = new WGPUBlendComponent { operation = WGPUBlendOperation.Add, srcFactor = WGPUBlendFactor.SrcAlpha, dstFactor = WGPUBlendFactor.OneMinusSrcAlpha },
            alpha = new WGPUBlendComponent { operation = WGPUBlendOperation.Add, srcFactor = WGPUBlendFactor.One, dstFactor = WGPUBlendFactor.OneMinusSrcAlpha },
        };
        var colorTarget = new WGPUColorTargetState { format = targetFormat, blend = &blend, writeMask = WGPU.WGPUColorWriteMask_All };
        var fragment = new WGPUFragmentState { module = _shader, entryPoint = WgpuUtil.Str("fs_main"u8), targetCount = 1, targets = &colorTarget };
        var descriptor = new WGPURenderPipelineDescriptor
        {
            label = WgpuUtil.Str("ui"u8),
            layout = _pipelineLayout,
            vertex = new WGPUVertexState { module = _shader, entryPoint = WgpuUtil.Str("vs_main"u8), bufferCount = 1, buffers = &vertexLayout },
            primitive = new WGPUPrimitiveState { topology = WGPUPrimitiveTopology.TriangleList, frontFace = WGPUFrontFace.CCW, cullMode = WGPUCullMode.None },
            multisample = new WGPUMultisampleState { count = 1, mask = 0xFFFFFFFF },
            fragment = &fragment,
        };
        var errors = _gpu.ErrorCount;
        var pipeline = WGPU.DeviceCreateRenderPipeline(_gpu.Device, &descriptor);
        _gpu.ThrowIfNewErrors(errors, "pipeline 'ui'");
        return pipeline;
    }

    public void Dispose()
    {
        foreach (var (texture, group) in _pictures.Values)
        {
            WGPU.BindGroupRelease((WGPUBindGroupImpl*)group);
            texture.Dispose();
        }
        _pictures.Clear();
        _atlas?.Dispose();
        _atlas = null;
        if (_common != null)
            WGPU.BindGroupRelease(_common);
        if (_quads != null)
            WGPU.BufferRelease(_quads);
        if (_uniforms != null)
            WGPU.BufferRelease(_uniforms);
        if (_sampler != null)
            WGPU.SamplerRelease(_sampler);
        if (_pipeline != null)
            WGPU.RenderPipelineRelease(_pipeline);
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        if (_pictureLayout != null)
            WGPU.BindGroupLayoutRelease(_pictureLayout);
        if (_commonLayout != null)
            WGPU.BindGroupLayoutRelease(_commonLayout);
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _common = null;
        _quads = null;
        _uniforms = null;
        _sampler = null;
        _pipeline = null;
        _pipelineLayout = null;
        _pictureLayout = null;
        _commonLayout = null;
        _shader = null;
    }
}
