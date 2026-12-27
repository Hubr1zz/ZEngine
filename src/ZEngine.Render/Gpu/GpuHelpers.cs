using System.Text;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>Small constructors for verbose WebGPU descriptors used by the passes.</summary>
public static unsafe class GpuHelpers
{
    public static WGPUBindGroupLayoutEntry BufferLayout(uint binding, ulong visibility, WGPUBufferBindingType type, bool hasDynamicOffset = false)
    {
        return new WGPUBindGroupLayoutEntry { binding = binding, visibility = visibility, buffer = new WGPUBufferBindingLayout { type = type, hasDynamicOffset = hasDynamicOffset ? 1u : 0u } };
    }

    public static WGPUBindGroupLayoutEntry TextureLayout(uint binding, ulong visibility, WGPUTextureSampleType sampleType, bool multisampled = false)
    {
        return new WGPUBindGroupLayoutEntry { binding = binding, visibility = visibility, texture = new WGPUTextureBindingLayout { sampleType = sampleType, viewDimension = WGPUTextureViewDimension._2D, multisampled = multisampled ? 1u : 0u } };
    }

    public static WGPUBindGroupLayoutEntry TextureArrayLayout(uint binding, ulong visibility, WGPUTextureSampleType sampleType = WGPUTextureSampleType.Float)
    {
        return new WGPUBindGroupLayoutEntry { binding = binding, visibility = visibility, texture = new WGPUTextureBindingLayout { sampleType = sampleType, viewDimension = WGPUTextureViewDimension._2DArray } };
    }

    public static WGPUBindGroupLayoutEntry Texture3DLayout(uint binding, ulong visibility, WGPUTextureSampleType sampleType = WGPUTextureSampleType.Float)
    {
        return new WGPUBindGroupLayoutEntry { binding = binding, visibility = visibility, texture = new WGPUTextureBindingLayout { sampleType = sampleType, viewDimension = WGPUTextureViewDimension._3D } };
    }

    /// <summary>Storage texture binding (compute writes; <paramref name="dimension"/> 2D, 2DArray or 3D).</summary>
    public static WGPUBindGroupLayoutEntry StorageTextureLayout(uint binding, ulong visibility, WGPUTextureFormat format, WGPUTextureViewDimension dimension, WGPUStorageTextureAccess access = WGPUStorageTextureAccess.WriteOnly)
    {
        return new WGPUBindGroupLayoutEntry { binding = binding, visibility = visibility, storageTexture = new WGPUStorageTextureBindingLayout { access = access, format = format, viewDimension = dimension } };
    }

    public static WGPUBindGroupLayoutEntry SamplerLayout(uint binding, ulong visibility, WGPUSamplerBindingType type = WGPUSamplerBindingType.Filtering)
    {
        return new WGPUBindGroupLayoutEntry { binding = binding, visibility = visibility, sampler = new WGPUSamplerBindingLayout { type = type } };
    }

    /// <summary>Sampler with the same address mode on all axes. Anisotropy above 1 requires linear filters.</summary>
    public static WGPUSamplerImpl* CreateSampler(GpuDevice gpu, ReadOnlySpan<byte> label, WGPUAddressMode address, WGPUFilterMode filter, WGPUMipmapFilterMode mipFilter, WGPUCompareFunction compare = WGPUCompareFunction.Undefined, ushort anisotropy = 1)
    {
        var descriptor = new WGPUSamplerDescriptor
        {
            label = WgpuUtil.Str(label),
            addressModeU = address,
            addressModeV = address,
            addressModeW = address,
            magFilter = filter,
            minFilter = filter,
            mipmapFilter = mipFilter,
            lodMinClamp = 0f,
            lodMaxClamp = 32f,
            compare = compare,
            maxAnisotropy = anisotropy,
        };
        return WGPU.DeviceCreateSampler(gpu.Device, &descriptor);
    }

    public static WGPUBindGroupEntry SamplerEntry(uint binding, WGPUSamplerImpl* sampler)
    {
        return new WGPUBindGroupEntry { binding = binding, sampler = sampler };
    }

    public static WGPUBindGroupEntry BufferEntry(uint binding, WGPUBufferImpl* buffer, ulong size, ulong offset = 0)
    {
        return new WGPUBindGroupEntry { binding = binding, buffer = buffer, offset = offset, size = size };
    }

    public static WGPUBindGroupEntry TextureEntry(uint binding, WGPUTextureViewImpl* view)
    {
        return new WGPUBindGroupEntry { binding = binding, textureView = view };
    }

    public static WGPUBindGroupLayoutImpl* CreateBindGroupLayout(GpuDevice gpu, string label, ReadOnlySpan<WGPUBindGroupLayoutEntry> entries)
    {
        var labelBytes = Encoding.UTF8.GetBytes(label);
        fixed (byte* labelPtr = labelBytes)
        fixed (WGPUBindGroupLayoutEntry* entriesPtr = entries)
        {
            var descriptor = new WGPUBindGroupLayoutDescriptor { label = View(labelPtr, labelBytes.Length), entryCount = (nuint)entries.Length, entries = entriesPtr };
            return WGPU.DeviceCreateBindGroupLayout(gpu.Device, &descriptor);
        }
    }

    public static WGPUBindGroupImpl* CreateBindGroup(GpuDevice gpu, string label, WGPUBindGroupLayoutImpl* layout, ReadOnlySpan<WGPUBindGroupEntry> entries)
    {
        var labelBytes = Encoding.UTF8.GetBytes(label);
        fixed (byte* labelPtr = labelBytes)
        fixed (WGPUBindGroupEntry* entriesPtr = entries)
        {
            var descriptor = new WGPUBindGroupDescriptor { label = View(labelPtr, labelBytes.Length), layout = layout, entryCount = (nuint)entries.Length, entries = entriesPtr };
            return WGPU.DeviceCreateBindGroup(gpu.Device, &descriptor);
        }
    }

    public static WGPUPipelineLayoutImpl* CreatePipelineLayout(GpuDevice gpu, string label, ReadOnlySpan<nint> bindGroupLayouts)
    {
        var labelBytes = Encoding.UTF8.GetBytes(label);
        fixed (byte* labelPtr = labelBytes)
        fixed (nint* layoutsPtr = bindGroupLayouts)
        {
            var descriptor = new WGPUPipelineLayoutDescriptor { label = View(labelPtr, labelBytes.Length), bindGroupLayoutCount = (nuint)bindGroupLayouts.Length, bindGroupLayouts = (WGPUBindGroupLayoutImpl**)layoutsPtr };
            return WGPU.DeviceCreatePipelineLayout(gpu.Device, &descriptor);
        }
    }

    /// <summary>
    /// Render pipeline with entry points vs_main/fs_main, triangle list, no blending. Two-sided (the geometry shader flips
    /// back-face normals) unless <paramref name="cullBackFaces"/>: then only counter-clockwise triangles are drawn.
    /// </summary>
    public static WGPURenderPipelineImpl* CreateRenderPipeline(GpuDevice gpu, string label, WGPUPipelineLayoutImpl* layout, WGPUShaderModuleImpl* shader, ReadOnlySpan<WGPUVertexBufferLayout> vertexBuffers, ReadOnlySpan<WGPUTextureFormat> colorFormats, WGPUTextureFormat depthFormat, bool cullBackFaces = false, string fragmentEntry = "fs_main")
    {
        return CreatePipeline(gpu, label, layout, shader, vertexBuffers, colorFormats, depthFormat, 0, 0f, true, cullBackFaces, fragmentEntry);
    }

    /// <summary>Depth-only pipeline (no fragment stage) with constant and slope-scaled depth bias, for shadow maps.</summary>
    public static WGPURenderPipelineImpl* CreateDepthOnlyPipeline(GpuDevice gpu, string label, WGPUPipelineLayoutImpl* layout, WGPUShaderModuleImpl* shader, ReadOnlySpan<WGPUVertexBufferLayout> vertexBuffers, WGPUTextureFormat depthFormat, int depthBias, float depthBiasSlope)
    {
        return CreatePipeline(gpu, label, layout, shader, vertexBuffers, [], depthFormat, depthBias, depthBiasSlope, false);
    }

    /// <summary>Depth-only pipeline with a fragment stage (alpha-tested shadow casters: fs_main discards, no color targets).</summary>
    public static WGPURenderPipelineImpl* CreateAlphaTestedDepthPipeline(GpuDevice gpu, string label, WGPUPipelineLayoutImpl* layout, WGPUShaderModuleImpl* shader, ReadOnlySpan<WGPUVertexBufferLayout> vertexBuffers, WGPUTextureFormat depthFormat, int depthBias, float depthBiasSlope)
    {
        return CreatePipeline(gpu, label, layout, shader, vertexBuffers, [], depthFormat, depthBias, depthBiasSlope, true);
    }

    private static WGPURenderPipelineImpl* CreatePipeline(GpuDevice gpu, string label, WGPUPipelineLayoutImpl* layout, WGPUShaderModuleImpl* shader, ReadOnlySpan<WGPUVertexBufferLayout> vertexBuffers, ReadOnlySpan<WGPUTextureFormat> colorFormats, WGPUTextureFormat depthFormat, int depthBias, float depthBiasSlope, bool hasFragment, bool cullBackFaces = false, string fragmentEntry = "fs_main")
    {
        var labelBytes = Encoding.UTF8.GetBytes(label);
        var entryBytes = Encoding.UTF8.GetBytes(fragmentEntry);
        var targets = stackalloc WGPUColorTargetState[colorFormats.Length];
        for (var i = 0; i < colorFormats.Length; i++)
            targets[i] = new WGPUColorTargetState { format = colorFormats[i], writeMask = WGPU.WGPUColorWriteMask_All };
        var keep = new WGPUStencilFaceState { compare = WGPUCompareFunction.Always, failOp = WGPUStencilOperation.Keep, depthFailOp = WGPUStencilOperation.Keep, passOp = WGPUStencilOperation.Keep };
        var depthStencil = new WGPUDepthStencilState
        {
            format = depthFormat,
            depthWriteEnabled = WGPUOptionalBool.True,
            depthCompare = WGPUCompareFunction.Less,
            stencilFront = keep,
            stencilBack = keep,
            stencilReadMask = 0xFFFFFFFF,
            stencilWriteMask = 0xFFFFFFFF,
            depthBias = depthBias,
            depthBiasSlopeScale = depthBiasSlope,
        };
        fixed (byte* labelPtr = labelBytes)
        fixed (byte* entryPtr = entryBytes)
        fixed (WGPUVertexBufferLayout* buffersPtr = vertexBuffers)
        {
            var fragment = new WGPUFragmentState { module = shader, entryPoint = View(entryPtr, entryBytes.Length), targetCount = (nuint)colorFormats.Length, targets = targets };
            var descriptor = new WGPURenderPipelineDescriptor
            {
                label = View(labelPtr, labelBytes.Length),
                layout = layout,
                vertex = new WGPUVertexState { module = shader, entryPoint = WgpuUtil.Str("vs_main"u8), bufferCount = (nuint)vertexBuffers.Length, buffers = buffersPtr },
                primitive = new WGPUPrimitiveState { topology = WGPUPrimitiveTopology.TriangleList, frontFace = WGPUFrontFace.CCW, cullMode = cullBackFaces ? WGPUCullMode.Back : WGPUCullMode.None },
                depthStencil = depthFormat == WGPUTextureFormat.Undefined ? null : &depthStencil,
                multisample = new WGPUMultisampleState { count = 1, mask = 0xFFFFFFFF },
                fragment = hasFragment ? &fragment : null,
            };
            var errors = gpu.ErrorCount;
            var pipeline = WGPU.DeviceCreateRenderPipeline(gpu.Device, &descriptor);
            gpu.ThrowIfNewErrors(errors, $"pipeline '{label}'");
            return pipeline;
        }
    }

    /// <summary>Compute pipeline running <paramref name="entryPoint"/> of <paramref name="shader"/>.</summary>
    public static WGPUComputePipelineImpl* CreateComputePipeline(GpuDevice gpu, string label, WGPUPipelineLayoutImpl* layout, WGPUShaderModuleImpl* shader, string entryPoint = "cs_main")
    {
        var labelBytes = Encoding.UTF8.GetBytes(label);
        var entryBytes = Encoding.UTF8.GetBytes(entryPoint);
        fixed (byte* labelPtr = labelBytes)
        fixed (byte* entryPtr = entryBytes)
        {
            var descriptor = new WGPUComputePipelineDescriptor
            {
                label = View(labelPtr, labelBytes.Length),
                layout = layout,
                compute = new WGPUComputeState { module = shader, entryPoint = View(entryPtr, entryBytes.Length) },
            };
            var errors = gpu.ErrorCount;
            var pipeline = WGPU.DeviceCreateComputePipeline(gpu.Device, &descriptor);
            gpu.ThrowIfNewErrors(errors, $"compute pipeline '{label}'");
            return pipeline;
        }
    }

    /// <summary>Compute pass, optionally timed (<see cref="GpuTimer.Writes"/>).</summary>
    public static WGPUComputePassEncoderImpl* BeginComputePass(WGPUCommandEncoderImpl* encoder, ReadOnlySpan<byte> label, WGPUPassTimestampWrites* timestamps = null)
    {
        var descriptor = new WGPUComputePassDescriptor { label = WgpuUtil.Str(label), timestampWrites = timestamps };
        return WGPU.CommandEncoderBeginComputePass(encoder, &descriptor);
    }

    public static void EndComputePass(WGPUComputePassEncoderImpl* pass)
    {
        WGPU.ComputePassEncoderEnd(pass);
        WGPU.ComputePassEncoderRelease(pass);
    }

    /// <summary>Workgroups needed to cover <paramref name="size"/> items with <paramref name="groupSize"/> per group.</summary>
    public static uint Groups(int size, int groupSize) => (uint)((size + groupSize - 1) / groupSize);

    /// <summary>Color attachment cleared to <paramref name="clear"/> and stored.</summary>
    public static WGPURenderPassColorAttachment ClearAttachment(WGPUTextureViewImpl* view, WGPUColor clear)
    {
        return new WGPURenderPassColorAttachment { view = view, depthSlice = WGPU.WGPU_DEPTH_SLICE_UNDEFINED, loadOp = WGPULoadOp.Clear, storeOp = WGPUStoreOp.Store, clearValue = clear };
    }

    public static WGPURenderPassEncoderImpl* BeginPass(WGPUCommandEncoderImpl* encoder, ReadOnlySpan<byte> label, ReadOnlySpan<WGPURenderPassColorAttachment> colors, WGPURenderPassDepthStencilAttachment* depth, WGPUPassTimestampWrites* timestamps = null)
    {
        fixed (WGPURenderPassColorAttachment* colorsPtr = colors)
        {
            var descriptor = new WGPURenderPassDescriptor { label = WgpuUtil.Str(label), colorAttachmentCount = (nuint)colors.Length, colorAttachments = colorsPtr, depthStencilAttachment = depth, timestampWrites = timestamps };
            return WGPU.CommandEncoderBeginRenderPass(encoder, &descriptor);
        }
    }

    public static void EndPass(WGPURenderPassEncoderImpl* pass)
    {
        WGPU.RenderPassEncoderEnd(pass);
        WGPU.RenderPassEncoderRelease(pass);
    }

    private static WGPUStringView View(byte* data, int length) => new() { data = (sbyte*)data, length = (nuint)length };
}
