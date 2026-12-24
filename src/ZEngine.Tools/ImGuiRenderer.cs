using System.Numerics;
using System.Runtime.InteropServices;
using Hexa.NET.ImGui;
using ZEngine.Render;
using ZEngine.Tools.Kit;
using ZEngine.WebGPU;

namespace ZEngine.Tools;

/// <summary>
/// wgpu renderer for Dear ImGui draw data. Supports <see cref="ImGuiBackendFlags.RendererHasTextures"/>: it creates,
/// updates and destroys the textures ImGui asks for (the dynamic font atlas), so CJK glyphs load on demand. One
/// pipeline (alpha blended textured triangles), dynamic vertex and index buffers that grow as needed, one scissor rect
/// per draw command. Draws into the target with load, after the frame (<see cref="IFrameOverlay"/>). Panels can show
/// their own RGBA images (<see cref="CreateImage"/>), and <see cref="Capture"/> copies the frame with the UI on it.
/// </summary>
internal sealed unsafe class ImGuiRenderer : IFrameOverlay, IDisposable
{
    private const ulong InitialVertexBytes = 64 * 1024;
    private const ulong InitialIndexBytes = 32 * 1024;

    private readonly GpuDevice _gpu;
    private readonly float _gamma;
    private readonly Dictionary<ulong, TextureEntry> _textures = [];
    private WGPUShaderModuleImpl* _shader;
    private WGPUBindGroupLayoutImpl* _commonLayout;
    private WGPUBindGroupLayoutImpl* _textureLayout;
    private WGPUPipelineLayoutImpl* _pipelineLayout;
    private WGPURenderPipelineImpl* _pipeline;
    private WGPUSamplerImpl* _sampler;
    private WGPUBufferImpl* _uniforms;
    private WGPUBindGroupImpl* _commonGroup;
    private WGPUBufferImpl* _vertexBuffer;
    private WGPUBufferImpl* _indexBuffer;
    private ulong _vertexCapacity;
    private ulong _indexCapacity;
    private byte[] _vertexStaging = [];
    private byte[] _indexStaging = [];
    private ulong _nextTextureId = 1;
    private ImDrawDataPtr _pending;

    [StructLayout(LayoutKind.Sequential)]
    private struct Uniforms
    {
        public Vector2 Scale;
        public Vector2 Translate;
        public float Gamma;
        public float Pad0;
        public float Pad1;
        public float Pad2;
    }

    private readonly record struct TextureEntry(nint Texture, nint View, nint BindGroup);

    /// <param name="targetFormat">Format of the target the overlay draws into; sRGB formats get gamma-corrected colors.</param>
    public ImGuiRenderer(GpuDevice gpu, WGPUTextureFormat targetFormat)
    {
        _gpu = gpu;
        _gamma = IsSrgb(targetFormat) ? 2.2f : 1f;
        _shader = gpu.CreateShader("imgui", LoadShader());
        _commonLayout = GpuHelpers.CreateBindGroupLayout(gpu, "imgui.common", [GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Vertex | WGPU.WGPUShaderStage_Fragment, WGPUBufferBindingType.Uniform), GpuHelpers.SamplerLayout(1, WGPU.WGPUShaderStage_Fragment)]);
        _textureLayout = GpuHelpers.CreateBindGroupLayout(gpu, "imgui.texture", [GpuHelpers.TextureLayout(0, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.Float)]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "imgui", [(nint)_commonLayout, (nint)_textureLayout]);
        _pipeline = CreatePipeline(targetFormat);
        _sampler = GpuHelpers.CreateSampler(gpu, "imgui"u8, WGPUAddressMode.ClampToEdge, WGPUFilterMode.Linear, WGPUMipmapFilterMode.Nearest);
        _uniforms = gpu.CreateBuffer("imgui.uniforms", (ulong)sizeof(Uniforms), WGPU.WGPUBufferUsage_Uniform);
        _commonGroup = GpuHelpers.CreateBindGroup(gpu, "imgui.common", _commonLayout, [GpuHelpers.BufferEntry(0, _uniforms, (ulong)sizeof(Uniforms)), GpuHelpers.SamplerEntry(1, _sampler)]);
    }

    /// <summary>Number of live GPU textures created for ImGui (font atlas pages).</summary>
    public int TextureCount => _textures.Count;

    /// <summary>
    /// When set, every <see cref="Encode"/> copies the target into it after the UI was drawn (UI verification
    /// screenshots; the normal captures stay without UI). The owner calls <see cref="Readback.Read"/> after the frame.
    /// </summary>
    public Readback? Capture { get; set; }

    /// <summary>Managed bytes the last <see cref="Encode"/> allocated (without the capture).</summary>
    public long EncodeAllocation { get; private set; }

    /// <summary>Queues the draw data of the frame just built (<see cref="ImGui.Render"/>) for the next <see cref="Encode"/>.</summary>
    public void Submit(ImDrawDataPtr drawData) => _pending = drawData;

    public void Encode(WGPUCommandEncoderImpl* encoder, RenderTarget target)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        Draw(encoder, target);
        EncodeAllocation = GC.GetAllocatedBytesForCurrentThread() - before;
        Capture?.EncodeCopy(encoder, target.CurrentTexture);
    }

    /// <summary>Uploads tightly packed RGBA8 pixels (top row first) as a texture for <see cref="Ui.Image"/>; free it with <see cref="DestroyImage"/>.</summary>
    public UiImage CreateImage(int width, int height, ReadOnlySpan<byte> rgba)
    {
        if (width <= 0 || height <= 0 || rgba.Length != width * height * 4)
            throw new ArgumentException($"image {width} x {height} needs {width * height * 4} RGBA bytes, got {rgba.Length}", nameof(rgba));
        var gpuTexture = new GpuTexture(_gpu, "imgui.image", width, height, WGPUTextureFormat.RGBA8Unorm, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopyDst);
        var group = GpuHelpers.CreateBindGroup(_gpu, "imgui.image", _textureLayout, [GpuHelpers.TextureEntry(0, gpuTexture.View)]);
        var destination = new WGPUTexelCopyTextureInfo { texture = gpuTexture.Texture, aspect = WGPUTextureAspect.All };
        var layout = new WGPUTexelCopyBufferLayout { bytesPerRow = (uint)(width * 4), rowsPerImage = (uint)height };
        var size = new WGPUExtent3D { width = (uint)width, height = (uint)height, depthOrArrayLayers = 1 };
        fixed (byte* pixels = rgba)
            WGPU.QueueWriteTexture(_gpu.Queue, &destination, pixels, (nuint)rgba.Length, &layout, &size);
        var id = _nextTextureId++;
        _textures[id] = new TextureEntry((nint)gpuTexture.Texture, (nint)gpuTexture.View, (nint)group);
        return new UiImage(new ImTextureRef(null, new ImTextureID(id)));
    }

    /// <summary>Makes a texture somebody else owns usable for <see cref="Ui.Image"/>; a new texture keeps the same image (<see cref="Show"/>).</summary>
    public UiImage CreateView(GpuTexture texture)
    {
        var id = _nextTextureId++;
        Show(id, texture);
        return new UiImage(new ImTextureRef(null, new ImTextureID(id)));
    }

    /// <summary>Lets <paramref name="image"/> show <paramref name="texture"/> from now on (the picture was resized).</summary>
    public void Show(UiImage image, GpuTexture texture) => Show(image.Texture.GetTexID().Handle, texture);

    private void Show(ulong id, GpuTexture texture)
    {
        if (_textures.Remove(id, out var old))
            Release(old);
        _textures[id] = new TextureEntry(0, 0, (nint)GpuHelpers.CreateBindGroup(_gpu, "imgui.view", _textureLayout, [GpuHelpers.TextureEntry(0, texture.View)]));
    }

    /// <summary>Releases an image made by <see cref="CreateImage"/>; draw commands still referring to it are skipped.</summary>
    public void DestroyImage(UiImage image)
    {
        if (_textures.Remove(image.Texture.GetTexID().Handle, out var entry))
            Release(entry);
    }

    private void Draw(WGPUCommandEncoderImpl* encoder, RenderTarget target)
    {
        var drawData = _pending;
        _pending = default;
        if (drawData.Handle == null)
            return;
        UpdateTextures(drawData);
        if (drawData.TotalVtxCount == 0 || drawData.DisplaySize.X <= 0 || drawData.DisplaySize.Y <= 0)
            return;
        var (vertexBytes, indexBytes) = UploadGeometry(drawData);
        WriteUniforms(drawData);

        var attachment = new WGPURenderPassColorAttachment { view = target.CurrentView, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store };
        var pass = GpuHelpers.BeginPass(encoder, "imgui"u8, [attachment], null);
        WGPU.RenderPassEncoderSetPipeline(pass, _pipeline);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, _commonGroup, 0, null);
        WGPU.RenderPassEncoderSetVertexBuffer(pass, 0, _vertexBuffer, 0, vertexBytes);
        WGPU.RenderPassEncoderSetIndexBuffer(pass, _indexBuffer, WGPUIndexFormat.Uint16, 0, indexBytes);
        WGPU.RenderPassEncoderSetViewport(pass, 0, 0, target.Width, target.Height, 0, 1);
        DrawLists(pass, drawData, target.Width, target.Height);
        GpuHelpers.EndPass(pass);
    }

    private void DrawLists(WGPURenderPassEncoderImpl* pass, ImDrawDataPtr drawData, int width, int height)
    {
        var origin = drawData.DisplayPos;
        var scale = drawData.FramebufferScale;
        WGPUBindGroupImpl* bound = null;
        var vertexBase = 0;
        var indexBase = 0;
        for (var i = 0; i < drawData.CmdListsCount; i++)
        {
            var list = drawData.CmdLists[i];
            for (var j = 0; j < list.CmdBuffer.Size; j++)
            {
                var command = list.CmdBuffer.Data + j;
                // No user callbacks are registered by the tools (ImDrawCallback_ResetRenderState included).
                if (command->UserCallback != null)
                    continue;
                var x0 = MathF.Max((command->ClipRect.X - origin.X) * scale.X, 0f);
                var y0 = MathF.Max((command->ClipRect.Y - origin.Y) * scale.Y, 0f);
                var x1 = MathF.Min((command->ClipRect.Z - origin.X) * scale.X, width);
                var y1 = MathF.Min((command->ClipRect.W - origin.Y) * scale.Y, height);
                if (x1 <= x0 || y1 <= y0)
                    continue;
                if (!_textures.TryGetValue(command->GetTexID().Handle, out var texture))
                    continue;
                var group = (WGPUBindGroupImpl*)texture.BindGroup;
                if (group != bound)
                    WGPU.RenderPassEncoderSetBindGroup(pass, 1, group, 0, null);
                bound = group;
                WGPU.RenderPassEncoderSetScissorRect(pass, (uint)x0, (uint)y0, (uint)(x1 - (uint)x0), (uint)(y1 - (uint)y0));
                WGPU.RenderPassEncoderDrawIndexed(pass, command->ElemCount, 1, (uint)indexBase + command->IdxOffset, vertexBase + (int)command->VtxOffset, 0);
            }
            vertexBase += list.VtxBuffer.Size;
            indexBase += list.IdxBuffer.Size;
        }
    }

    private (ulong VertexBytes, ulong IndexBytes) UploadGeometry(ImDrawDataPtr drawData)
    {
        var vertexBytes = (ulong)(drawData.TotalVtxCount * sizeof(ImDrawVert));
        // Queue writes need a multiple of 4 bytes; 16-bit indices may leave 2 over.
        var indexBytes = (ulong)(drawData.TotalIdxCount * sizeof(ushort) + 3) & ~3UL;
        EnsureBuffer(ref _vertexBuffer, ref _vertexCapacity, vertexBytes, InitialVertexBytes, "imgui.vertices", WGPU.WGPUBufferUsage_Vertex);
        EnsureBuffer(ref _indexBuffer, ref _indexCapacity, indexBytes, InitialIndexBytes, "imgui.indices", WGPU.WGPUBufferUsage_Index);
        if (_vertexStaging.Length < (int)vertexBytes)
            _vertexStaging = new byte[_vertexCapacity];
        if (_indexStaging.Length < (int)indexBytes)
            _indexStaging = new byte[_indexCapacity];
        var vertexOffset = 0;
        var indexOffset = 0;
        for (var i = 0; i < drawData.CmdListsCount; i++)
        {
            var list = drawData.CmdLists[i];
            var listVertexBytes = list.VtxBuffer.Size * sizeof(ImDrawVert);
            var listIndexBytes = list.IdxBuffer.Size * sizeof(ushort);
            new ReadOnlySpan<byte>(list.VtxBuffer.Data, listVertexBytes).CopyTo(_vertexStaging.AsSpan(vertexOffset));
            new ReadOnlySpan<byte>(list.IdxBuffer.Data, listIndexBytes).CopyTo(_indexStaging.AsSpan(indexOffset));
            vertexOffset += listVertexBytes;
            indexOffset += listIndexBytes;
        }
        _gpu.Write<byte>(_vertexBuffer, 0, _vertexStaging.AsSpan(0, (int)vertexBytes));
        _gpu.Write<byte>(_indexBuffer, 0, _indexStaging.AsSpan(0, (int)indexBytes));
        return (vertexBytes, indexBytes);
    }

    private void EnsureBuffer(ref WGPUBufferImpl* buffer, ref ulong capacity, ulong bytes, ulong initial, string label, ulong usage)
    {
        if (buffer != null && capacity >= bytes)
            return;
        if (buffer != null)
            WGPU.BufferRelease(buffer);
        capacity = Math.Max(capacity, initial);
        while (capacity < bytes)
            capacity *= 2;
        buffer = _gpu.CreateBuffer(label, capacity, usage);
    }

    private void WriteUniforms(ImDrawDataPtr drawData)
    {
        var size = drawData.DisplaySize;
        var origin = drawData.DisplayPos;
        var scale = new Vector2(2f / size.X, -2f / size.Y);
        var uniforms = new Uniforms { Scale = scale, Translate = new Vector2(-1f - origin.X * scale.X, 1f - origin.Y * scale.Y), Gamma = _gamma };
        _gpu.Write(_uniforms, uniforms);
    }

    // ---- textures (ImGuiBackendFlags.RendererHasTextures) --------------------------------------------------

    private void UpdateTextures(ImDrawDataPtr drawData)
    {
        var textures = drawData.Textures;
        for (var i = 0; i < textures.Size; i++)
        {
            var texture = textures[i];
            if (texture.Status != ImTextureStatus.Ok)
                UpdateTexture(texture);
        }
    }

    private void UpdateTexture(ImTextureDataPtr texture)
    {
        switch (texture.Status)
        {
            case ImTextureStatus.WantCreate:
                CreateTexture(texture);
                break;
            case ImTextureStatus.WantUpdates:
                var id = texture.GetTexID().Handle;
                var rect = texture.UpdateRect;
                Upload(_textures[id], texture, rect.X, rect.Y, rect.W, rect.H);
                texture.SetStatus(ImTextureStatus.Ok);
                break;
            case ImTextureStatus.WantDestroy:
                if (texture.UnusedFrames > 0)
                    DestroyTexture(texture);
                break;
        }
    }

    private void CreateTexture(ImTextureDataPtr texture)
    {
        if (texture.Format != ImTextureFormat.Rgba32)
            throw new NotSupportedException($"ImGui texture format {texture.Format} (only RGBA32 is supported)");
        var gpuTexture = new GpuTexture(_gpu, "imgui.texture", texture.Width, texture.Height, WGPUTextureFormat.RGBA8Unorm, WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopyDst);
        var group = GpuHelpers.CreateBindGroup(_gpu, "imgui.texture", _textureLayout, [GpuHelpers.TextureEntry(0, gpuTexture.View)]);
        // GpuTexture owns texture and view; keep the raw handles and release them in DestroyTexture.
        var entry = new TextureEntry((nint)gpuTexture.Texture, (nint)gpuTexture.View, (nint)group);
        var id = _nextTextureId++;
        _textures[id] = entry;
        Upload(entry, texture, 0, 0, texture.Width, texture.Height);
        texture.SetTexID(new ImTextureID(id));
        texture.SetStatus(ImTextureStatus.Ok);
    }

    private void Upload(TextureEntry entry, ImTextureDataPtr texture, int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
            return;
        var pitch = texture.GetPitch();
        var destination = new WGPUTexelCopyTextureInfo { texture = (WGPUTextureImpl*)entry.Texture, origin = new WGPUOrigin3D { x = (uint)x, y = (uint)y }, aspect = WGPUTextureAspect.All };
        var layout = new WGPUTexelCopyBufferLayout { bytesPerRow = (uint)pitch, rowsPerImage = (uint)height };
        var size = new WGPUExtent3D { width = (uint)width, height = (uint)height, depthOrArrayLayers = 1 };
        var bytes = (nuint)(pitch * (height - 1) + width * texture.BytesPerPixel);
        WGPU.QueueWriteTexture(_gpu.Queue, &destination, texture.GetPixelsAt(x, y), bytes, &layout, &size);
    }

    private void DestroyTexture(ImTextureDataPtr texture)
    {
        var id = texture.GetTexID().Handle;
        if (_textures.Remove(id, out var entry))
            Release(entry);
        texture.SetTexID(ImTextureID.Null);
        texture.SetStatus(ImTextureStatus.Destroyed);
    }

    private static void Release(TextureEntry entry)
    {
        WGPU.BindGroupRelease((WGPUBindGroupImpl*)entry.BindGroup);
        if (entry.Texture == 0)
            return;
        WGPU.TextureViewRelease((WGPUTextureViewImpl*)entry.View);
        WGPU.TextureDestroy((WGPUTextureImpl*)entry.Texture);
        WGPU.TextureRelease((WGPUTextureImpl*)entry.Texture);
    }

    /// <summary>Releases the GPU textures of every ImGui texture of the current context and marks them destroyed.</summary>
    public void DestroyContextTextures()
    {
        var textures = ImGui.GetPlatformIO().Textures;
        for (var i = 0; i < textures.Size; i++)
        {
            var texture = textures[i];
            if (texture.RefCount == 1 && !texture.GetTexID().IsNull)
                DestroyTexture(texture);
        }
    }

    // ---- setup ---------------------------------------------------------------------------------------------

    private WGPURenderPipelineImpl* CreatePipeline(WGPUTextureFormat targetFormat)
    {
        var attributes = stackalloc WGPUVertexAttribute[3];
        attributes[0] = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32x2, offset = 0, shaderLocation = 0 };
        attributes[1] = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32x2, offset = 8, shaderLocation = 1 };
        attributes[2] = new WGPUVertexAttribute { format = WGPUVertexFormat.Unorm8x4, offset = 16, shaderLocation = 2 };
        var vertexLayout = new WGPUVertexBufferLayout { stepMode = WGPUVertexStepMode.Vertex, arrayStride = (ulong)sizeof(ImDrawVert), attributeCount = 3, attributes = attributes };
        var blend = new WGPUBlendState
        {
            color = new WGPUBlendComponent { operation = WGPUBlendOperation.Add, srcFactor = WGPUBlendFactor.SrcAlpha, dstFactor = WGPUBlendFactor.OneMinusSrcAlpha },
            alpha = new WGPUBlendComponent { operation = WGPUBlendOperation.Add, srcFactor = WGPUBlendFactor.One, dstFactor = WGPUBlendFactor.OneMinusSrcAlpha },
        };
        var colorTarget = new WGPUColorTargetState { format = targetFormat, blend = &blend, writeMask = WGPU.WGPUColorWriteMask_All };
        var fragment = new WGPUFragmentState { module = _shader, entryPoint = WgpuUtil.Str("fs_main"u8), targetCount = 1, targets = &colorTarget };
        var descriptor = new WGPURenderPipelineDescriptor
        {
            label = WgpuUtil.Str("imgui"u8),
            layout = _pipelineLayout,
            vertex = new WGPUVertexState { module = _shader, entryPoint = WgpuUtil.Str("vs_main"u8), bufferCount = 1, buffers = &vertexLayout },
            primitive = new WGPUPrimitiveState { topology = WGPUPrimitiveTopology.TriangleList, frontFace = WGPUFrontFace.CCW, cullMode = WGPUCullMode.None },
            multisample = new WGPUMultisampleState { count = 1, mask = 0xFFFFFFFF },
            fragment = &fragment,
        };
        var errors = _gpu.ErrorCount;
        var pipeline = WGPU.DeviceCreateRenderPipeline(_gpu.Device, &descriptor);
        _gpu.ThrowIfNewErrors(errors, "pipeline 'imgui'");
        return pipeline;
    }

    private static bool IsSrgb(WGPUTextureFormat format) => format == WGPUTextureFormat.BGRA8UnormSrgb || format == WGPUTextureFormat.RGBA8UnormSrgb;

    private static string LoadShader()
    {
        const string resource = "ZEngine.Tools.Shaders.imgui.wgsl";
        using var stream = typeof(ImGuiRenderer).Assembly.GetManifestResourceStream(resource) ?? throw new FileNotFoundException($"embedded shader '{resource}' not found");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public void Dispose()
    {
        foreach (var entry in _textures.Values)
            Release(entry);
        _textures.Clear();
        if (_vertexBuffer != null)
            WGPU.BufferRelease(_vertexBuffer);
        if (_indexBuffer != null)
            WGPU.BufferRelease(_indexBuffer);
        if (_commonGroup != null)
            WGPU.BindGroupRelease(_commonGroup);
        if (_uniforms != null)
            WGPU.BufferRelease(_uniforms);
        if (_sampler != null)
            WGPU.SamplerRelease(_sampler);
        if (_pipeline != null)
            WGPU.RenderPipelineRelease(_pipeline);
        if (_pipelineLayout != null)
            WGPU.PipelineLayoutRelease(_pipelineLayout);
        if (_textureLayout != null)
            WGPU.BindGroupLayoutRelease(_textureLayout);
        if (_commonLayout != null)
            WGPU.BindGroupLayoutRelease(_commonLayout);
        if (_shader != null)
            WGPU.ShaderModuleRelease(_shader);
        _vertexBuffer = null;
        _indexBuffer = null;
        _commonGroup = null;
        _uniforms = null;
        _sampler = null;
        _pipeline = null;
        _pipelineLayout = null;
        _textureLayout = null;
        _commonLayout = null;
        _shader = null;
    }
}
