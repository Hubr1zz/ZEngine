using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Render;
using ZEngine.WebGPU;

namespace ZEngine.Editor;

/// <summary>Draws the ground grid (plane y = 0) into the finished picture, behind what stands on it.</summary>
internal sealed unsafe class GridPass : IDisposable
{
    private const string Resource = "ZEngine.Editor.Shaders.grid.wgsl";
    private const float StrongEvery = 10f;
    private const float Reach = 80f;

    [StructLayout(LayoutKind.Sequential)]
    private struct Uniforms
    {
        public Matrix4x4 ViewProj;
        public Matrix4x4 Inverse;
        public Vector4 Camera;
        public Vector4 Line;
        public Vector4 AxisX;
        public Vector4 AxisZ;
        public Vector4 Spacing;
    }

    private readonly GpuDevice _gpu;
    private readonly WGPUShaderModuleImpl* _shader;
    private readonly WGPUBindGroupLayoutImpl* _layout;
    private readonly WGPUPipelineLayoutImpl* _pipelineLayout;
    private readonly WGPURenderPipelineImpl* _pipeline;
    private readonly WGPUBufferImpl* _uniforms;
    private WGPUBindGroupImpl* _group;
    private WGPUTextureViewImpl* _depth;

    public GridPass(GpuDevice gpu, WGPUTextureFormat format)
    {
        _gpu = gpu;
        _shader = gpu.CreateShader("grid", OutlinePass.LoadShader(Resource));
        _layout = GpuHelpers.CreateBindGroupLayout(gpu, "grid", [GpuHelpers.BufferLayout(0, WGPU.WGPUShaderStage_Fragment, WGPUBufferBindingType.Uniform), GpuHelpers.TextureLayout(1, WGPU.WGPUShaderStage_Fragment, WGPUTextureSampleType.Depth)]);
        _pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "grid", [(nint)_layout]);
        _pipeline = CreatePipeline(format);
        _uniforms = gpu.CreateBuffer("grid.uniforms", (ulong)sizeof(Uniforms), WGPU.WGPUBufferUsage_Uniform);
    }

    /// <summary>Distance of the fine lines in meters.</summary>
    public float Spacing { get; set; } = 1f;

    public bool Visible { get; set; } = true;

    public void Encode(WGPUCommandEncoderImpl* encoder, WGPUTextureViewImpl* target, GpuTexture depth, in Matrix4x4 viewProjection, Vector3 camera, Vector4 line, Vector4 axisX, Vector4 axisZ)
    {
        if (!Visible || !Matrix4x4.Invert(viewProjection, out var inverse))
            return;
        if (_depth != depth.View)
        {
            if (_group != null)
                WGPU.BindGroupRelease(_group);
            _depth = depth.View;
            _group = GpuHelpers.CreateBindGroup(_gpu, "grid", _layout, [GpuHelpers.BufferEntry(0, _uniforms, (ulong)sizeof(Uniforms)), GpuHelpers.TextureEntry(1, _depth)]);
        }
        _gpu.Write(_uniforms, new Uniforms { ViewProj = viewProjection, Inverse = inverse, Camera = new Vector4(camera, 1f), Line = line, AxisX = axisX, AxisZ = axisZ, Spacing = new Vector4(Spacing, Spacing * StrongEvery, Reach, 0f) });
        var attachment = new WGPURenderPassColorAttachment { view = target, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Load, storeOp = WGPUStoreOp.Store };
        var pass = GpuHelpers.BeginPass(encoder, "grid"u8, [attachment], null);
        WGPU.RenderPassEncoderSetPipeline(pass, _pipeline);
        WGPU.RenderPassEncoderSetBindGroup(pass, 0, _group, 0, null);
        WGPU.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
        GpuHelpers.EndPass(pass);
    }

    private WGPURenderPipelineImpl* CreatePipeline(WGPUTextureFormat format)
    {
        var blend = new WGPUBlendState
        {
            color = new WGPUBlendComponent { operation = WGPUBlendOperation.Add, srcFactor = WGPUBlendFactor.SrcAlpha, dstFactor = WGPUBlendFactor.OneMinusSrcAlpha },
            alpha = new WGPUBlendComponent { operation = WGPUBlendOperation.Add, srcFactor = WGPUBlendFactor.Zero, dstFactor = WGPUBlendFactor.One },
        };
        var target = new WGPUColorTargetState { format = format, blend = &blend, writeMask = WGPU.WGPUColorWriteMask_All };
        var fragment = new WGPUFragmentState { module = _shader, entryPoint = WgpuUtil.Str("fs_main"u8), targetCount = 1, targets = &target };
        var descriptor = new WGPURenderPipelineDescriptor
        {
            label = WgpuUtil.Str("grid"u8),
            layout = _pipelineLayout,
            vertex = new WGPUVertexState { module = _shader, entryPoint = WgpuUtil.Str("vs_main"u8) },
            primitive = new WGPUPrimitiveState { topology = WGPUPrimitiveTopology.TriangleList, frontFace = WGPUFrontFace.CCW, cullMode = WGPUCullMode.None },
            multisample = new WGPUMultisampleState { count = 1, mask = 0xFFFFFFFF },
            fragment = &fragment,
        };
        var errors = _gpu.ErrorCount;
        var pipeline = WGPU.DeviceCreateRenderPipeline(_gpu.Device, &descriptor);
        _gpu.ThrowIfNewErrors(errors, "pipeline 'grid'");
        return pipeline;
    }

    public void Dispose()
    {
        if (_group != null)
            WGPU.BindGroupRelease(_group);
        WGPU.BufferRelease(_uniforms);
        WGPU.RenderPipelineRelease(_pipeline);
        WGPU.PipelineLayoutRelease(_pipelineLayout);
        WGPU.BindGroupLayoutRelease(_layout);
        WGPU.ShaderModuleRelease(_shader);
    }
}
