using System.Buffers.Binary;
using ZEngine.Render;
using ZEngine.WebGPU;

namespace ZEngine.Tests;

/// <summary>
/// Compute infrastructure for the froxel passes (needs a GPU adapter): a compute pipeline writes a 3D RGBA16Float storage
/// texture inside a timed compute pass; the texels are read back.
/// </summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class ComputeTests
{
    private const int Size = 4;
    private const int BytesPerTexel = 8;
    private const uint RowBytes = 256;

    private const string Shader = """
        @group(0) @binding(0) var output: texture_storage_3d<rgba16float, write>;

        @compute @workgroup_size(4, 4, 4)
        fn cs_main(@builtin(global_invocation_id) id: vec3u) {
            textureStore(output, vec3i(id), vec4f(vec3f(id) * 0.25, 1.0));
        }
        """;

    [Fact]
    public void ComputePassWritesA3DStorageTexture()
    {
        using var gpu = GpuDevice.Create(null);
        using var texture = GpuTexture.Create3D(gpu, "compute.test", Size, Size, Size, WGPUTextureFormat.RGBA16Float, WGPU.WGPUTextureUsage_StorageBinding | WGPU.WGPUTextureUsage_CopySrc);
        Assert.True(texture.Is3D);
        var shader = gpu.CreateShader("compute.test.wgsl", Shader);
        var layout = GpuHelpers.CreateBindGroupLayout(gpu, "compute.test.bgl", [GpuHelpers.StorageTextureLayout(0, WGPU.WGPUShaderStage_Compute, WGPUTextureFormat.RGBA16Float, WGPUTextureViewDimension._3D)]);
        var pipelineLayout = GpuHelpers.CreatePipelineLayout(gpu, "compute.test.layout", [(nint)layout]);
        var pipeline = GpuHelpers.CreateComputePipeline(gpu, "compute.test", pipelineLayout, shader);
        var group = GpuHelpers.CreateBindGroup(gpu, "compute.test.bg", layout, [GpuHelpers.TextureEntry(0, texture.View)]);
        var bufferBytes = RowBytes * Size * Size;
        var buffer = gpu.CreateBuffer("compute.test.read", bufferBytes, WGPU.WGPUBufferUsage_MapRead | WGPU.WGPUBufferUsage_CopyDst);
        GpuTimer? timer = null;
        if (gpu.HasTimestamps)
            timer = new GpuTimer(gpu);
        try
        {
            var encoder = WGPU.DeviceCreateCommandEncoder(gpu.Device, null);
            WGPUPassTimestampWrites* timestamps = null;
            if (timer != null)
                timestamps = timer.Writes(GpuTimer.LightingBegin, GpuTimer.LightingEnd);
            var pass = GpuHelpers.BeginComputePass(encoder, "compute.test"u8, timestamps);
            WGPU.ComputePassEncoderSetPipeline(pass, pipeline);
            WGPU.ComputePassEncoderSetBindGroup(pass, 0, group, 0, null);
            var groups = GpuHelpers.Groups(Size, 4);
            WGPU.ComputePassEncoderDispatchWorkgroups(pass, groups, groups, groups);
            GpuHelpers.EndComputePass(pass);
            var source = new WGPUTexelCopyTextureInfo { texture = texture.Texture, aspect = WGPUTextureAspect.All };
            var destination = new WGPUTexelCopyBufferInfo { buffer = buffer, layout = new WGPUTexelCopyBufferLayout { bytesPerRow = RowBytes, rowsPerImage = Size } };
            var extent = new WGPUExtent3D { width = Size, height = Size, depthOrArrayLayers = Size };
            WGPU.CommandEncoderCopyTextureToBuffer(encoder, &source, &destination, &extent);
            // Resolved after the texture copy: with wgpu-native the 3D copy read zeros when it followed the resolve.
            timer?.Resolve(encoder);
            var commands = WGPU.CommandEncoderFinish(encoder, null);
            WGPU.CommandEncoderRelease(encoder);
            WGPU.QueueSubmit(gpu.Queue, 1, &commands);
            WGPU.CommandBufferRelease(commands);

            Assert.True(WgpuUtil.MapReadSync(gpu.Instance, gpu.Device, buffer, 0, bufferBytes, out var message), message);
            var data = new ReadOnlySpan<byte>(WGPU.BufferGetConstMappedRange(buffer, 0, bufferBytes), (int)bufferBytes).ToArray();
            WGPU.BufferUnmap(buffer);
            for (var z = 0; z < Size; z++)
            {
                for (var y = 0; y < Size; y++)
                {
                    for (var x = 0; x < Size; x++)
                    {
                        var offset = (int)(z * Size * RowBytes + y * RowBytes) + x * BytesPerTexel;
                        Assert.Equal(x * 0.25f, (float)BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan(offset)));
                        Assert.Equal(y * 0.25f, (float)BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan(offset + 2)));
                        Assert.Equal(z * 0.25f, (float)BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan(offset + 4)));
                    }
                }
            }
            if (timer != null)
                Assert.True(timer.Read().LightingMs >= 0);
            Assert.Equal(0, gpu.ErrorCount);
        }
        finally
        {
            timer?.Dispose();
            WGPU.BufferRelease(buffer);
            WGPU.BindGroupRelease(group);
            WGPU.ComputePipelineRelease(pipeline);
            WGPU.PipelineLayoutRelease(pipelineLayout);
            WGPU.BindGroupLayoutRelease(layout);
            WGPU.ShaderModuleRelease(shader);
        }
    }
}
