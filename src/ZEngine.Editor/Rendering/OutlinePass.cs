using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Render;
using ZEngine.WebGPU;

namespace ZEngine.Editor;

/// <summary>Draws the outline of the selected meshes over the finished picture, also where something hides them.</summary>
internal sealed unsafe class OutlinePass : IDisposable
{
    private const string Resource = "ZEngine.Editor.Shaders.outline.wgsl";
    private const float ActiveValue = 1f;
    private const float SelectedValue = 0.5f;

    [StructLayout(LayoutKind.Sequential)]
    private struct Uniforms
    {
        public Matrix4x4 ViewProj;
        public Vector4 Selected;
        public Vector4 Active;
        public float Radius;
        public float Pad0;
        public float Pad1;
        public float Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Item
    {
        public Matrix4x4 Model;
        public Vector4 Value;
    }

    private readonly GpuDevice _gpu;
    private readonly WGPUShaderModuleImpl* _shader;
    private readonly WGPUBindGroupLayoutImpl* _itemLayout;
    private readonly WGPUBindGroupLayoutImpl* _maskLayout;
    private readonly WGPUPipelineLayoutImpl* _maskPipelineLayout;
    private readonly WGPUPipelineLayoutImpl* _edgePipelineLayout;
    private readonly WGPURenderPipelineImpl* _maskPipeline;
    private readonly WGPURenderPipelineImpl* _edgePipeline;
    private readonly WGPUBufferImpl* _uniforms;
    private WGPUBufferImpl* _items;
    private WGPUBindGroupImpl* _itemGroup;
    private GpuTexture? _mask;
    private WGPUBindGroupImpl* _maskGroup;
    private Item[] _staging = new Item[64];
    private int[] _meshes = new int[64];
    private int _count;

    public OutlinePass(GpuDevice gpu, WGPUTextureFormat format)
    {
        _gpu = gpu;
        _shader = gpu.CreateShader("outline", LoadShader(Resource));
        _itemLayout = GpuHelpers.CreateBindGroupLayout(gpu, "outline.items", [GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Vertex | WGPU.WGPUShaderStage_Fragment, WGPUBufferBindingType.Uniform), GpuHelpers.BufferLayout(1, WGPU.WGPUShaderStage_Vertex, WGPUBufferBindingType.ReadOnlyStorage)]);
        _maskLayout = GpuHelpers.CreateBindGroupLayout(gpu, "outline.mask", [GpuHelpers.TextureLayout(0, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.UnfilterableFloat)]);
        _maskPipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "outline.mask", [(nint)_itemLayout]);
        _edgePipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "outline.edge", [(nint)_itemLayout, (nint)_maskLayout]);
        _maskPipeline = CreatePipeline("outline.mask"u8, _maskPipelineLayout, WGPUTextureFormat.R8Unorm, false);
        _edgePipeline = CreatePipeline("outline.edge"u8, _edgePipelineLayout, format, true);
        _uniforms = gpu.CreateBuffer("outline.uniforms", (ulong)sizeof(Uniforms), WGPU.WGPUBufferUsage_Uniform);
        CreateItems();
    }

    public void Resize(int width, int height)
    {
        _mask?.Dispose();
        if (_maskGroup != null)
            WGPU.BindGroupRelease(_maskGroup);
        _mask = new GpuTexture(_gpu, "outline.mask", width, height, WGPUTextureFormat.R8Unorm, WGPU.WGPUTextureUsage_RenderAttachment | WGPU.WGPUTextureUsage_TextureBinding);
        _maskGroup = GpuHelpers.CreateBindGroup(_gpu, "outline.mask", _maskLayout, [GpuHelpers.TextureEntry(0, _mask.View)]);
    }

    /// <summary>Forgets the instances of the last frame.</summary>
    public void Clear() => _count = 0;

    /// <summary>Outlines an instance this frame.</summary>
    public void Add(in MeshInstance instance, bool active)
    {
        if (_count == _staging.Length)
        {
            Array.Resize(ref _staging, _count * 2);
            Array.Resize(ref _meshes, _count * 2);
            CreateItems();
        }
        _staging[_count] = new Item { Model = instance.World, Value = new Vector4(active ? ActiveValue : SelectedValue) };
        _meshes[_count++] = instance.MeshIndex;
    }

    public void Encode(WGPUCommandEncoderImpl* encoder, WGPUTextureViewImpl* target, MeshPool pool, IReadOnlyList<MeshRange> meshes, in Matrix4x4 viewProjection, Vector4 selected, Vector4 active, float radius)
    {
        if (_count == 0 || _mask == null)
            return;
        _gpu.Write(_uniforms, new Uniforms { ViewProj = viewProjection, Selected = selected, Active = active, Radius = radius });
        _gpu.Write<Item>(_items, 0, _staging.AsSpan(0, _count));
        var pass = GpuHelpers.BeginPass(encoder, "outline.mask"u8, [GpuHelpers.ClearAttachment(_mask.View, default)], null);
        WGPU.RenderPassEncoderSetPipeline(pass, _maskPipeline);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, _itemGroup, 0, null);
        WGPU.RenderPassEncoderSetVertexBuffer(pass, 0, pool.VertexBuffer, 0, pool.VertexBytes);
        WGPU.RenderPassEncoderSetIndexBuffer(pass, pool.IndexBuffer, WGPUIndexFormat.Uint32, 0, pool.IndexBytes);
        for (var i = 0; i < _count; i++)
        {
            // A scene swapped since the selection was read has other meshes for a frame.
            if (_meshes[i] >= meshes.Count)
                continue;
            var range = meshes[_meshes[i]];
            if (range.IsEmpty)
                continue;
            WGPU.RenderPassEncoderDrawIndexed(pass, range.IndexCount, 1, range.FirstIndex, (int)range.BaseVertex, (uint)i);
        }
        GpuHelpers.EndPass(pass);

        var attachment = new WGPURenderPassColorAttachment { view = target, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store };
        pass = GpuHelpers.BeginPass(encoder, "outline.edge"u8, [attachment], null);
        WGPU.RenderPassEncoderSetPipeline(pass, _edgePipeline);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, _itemGroup, 0, null);
        WGPU.RenderPassEncoderSetBindGroup(pass, 1, _maskGroup, 0, null);
        WGPU.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
        GpuHelpers.EndPass(pass);
    }

    private void CreateItems()
    {
        if (_itemGroup != null)
            WGPU.BindGroupRelease(_itemGroup);
        if (_items != null)
            WGPU.BufferRelease(_items);
        var size = (ulong)(_staging.Length * sizeof(Item));
        _items = _gpu.CreateBuffer("outline.items", size, WGPU.WGPUBufferUsage_Storage);
        _itemGroup = GpuHelpers.CreateBindGroup(_gpu, "outline.items", _itemLayout, [GpuHelpers.BufferEntry(0, _uniforms, (ulong)sizeof(Uniforms)), GpuHelpers.BufferEntry(1, _items, size)]);
    }

    private WGPURenderPipelineImpl* CreatePipeline(ReadOnlySpan<byte> label, WGPUPipelineLayoutImpl* layout, WGPUTextureFormat format, bool edge)
    {
        var attribute = new WGPUVertexAttribute { format = WGPUVertexFormat.Float32x3, offset = 0, shaderLocation = 0 };
        var vertices = new WGPUVertexBufferLayout { stepMode = WGPUVertexStepMode.Vertex, arrayStride = Mesh.Stride, attributeCount = 1, attributes = &attribute };
        // The mask keeps the active object's value where two overlap; the edge fades into the picture.
        var largest = new WGPUBlendComponent { operation = WGPUBlendOperation.Max, srcFactor = WGPUBlendFactor.One, dstFactor = WGPUBlendFactor.One };
        var blend = new WGPUBlendState { color = largest, alpha = largest };
        if (edge)
        {
            blend.color = new WGPUBlendComponent { operation = WGPUBlendOperation.Add, srcFactor = WGPUBlendFactor.SrcAlpha, dstFactor = WGPUBlendFactor.OneMinusSrcAlpha };
            blend.alpha = new WGPUBlendComponent { operation = WGPUBlendOperation.Add, srcFactor = WGPUBlendFactor.Zero, dstFactor = WGPUBlendFactor.One };
        }
        var target = new WGPUColorTargetState { format = format, blend = &blend, writeMask = WGPU.WGPUColorWriteMask_All };
        var fragment = new WGPUFragmentState { module = _shader, entryPoint = WgpuUtil.Str(edge ? "fs_edge"u8 : "fs_mask"u8), targetCount = 1, targets = &target };
        var descriptor = new WGPURenderPipelineDescriptor
        {
            label = WgpuUtil.Str(label),
            layout = layout,
            vertex = new WGPUVertexState { module = _shader, entryPoint = WgpuUtil.Str(edge ? "vs_edge"u8 : "vs_mask"u8), bufferCount = edge ? 0u : 1u, buffers = edge ? null : &vertices },
            primitive = new WGPUPrimitiveState { topology = WGPUPrimitiveTopology.TriangleList, frontFace = WGPUFrontFace.CCW, cullMode = WGPUCullMode.None },
            multisample = new WGPUMultisampleState { count = 1, mask = 0xFFFFFFFF },
            fragment = &fragment,
        };
        var errors = _gpu.ErrorCount;
        var pipeline = WGPU.DeviceCreateRenderPipeline(_gpu.Device, &descriptor);
        _gpu.ThrowIfNewErrors(errors, "pipeline 'outline'");
        return pipeline;
    }

    internal static string LoadShader(string resource)
    {
        using var stream = typeof(OutlinePass).Assembly.GetManifestResourceStream(resource) ?? throw new FileNotFoundException($"embedded shader '{resource}' not found");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public void Dispose()
    {
        _mask?.Dispose();
        if (_maskGroup != null)
            WGPU.BindGroupRelease(_maskGroup);
        WGPU.BindGroupRelease(_itemGroup);
        WGPU.BufferRelease(_items);
        WGPU.BufferRelease(_uniforms);
        WGPU.RenderPipelineRelease(_edgePipeline);
        WGPU.RenderPipelineRelease(_maskPipeline);
        WGPU.PipelineLayoutRelease(_edgePipelineLayout);
        WGPU.PipelineLayoutRelease(_maskPipelineLayout);
        WGPU.BindGroupLayoutRelease(_maskLayout);
        WGPU.BindGroupLayoutRelease(_itemLayout);
        WGPU.ShaderModuleRelease(_shader);
    }
}
