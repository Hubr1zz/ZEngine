using ZEngine.Render;
using ZEngine.WebGPU;

namespace ZEngine.Tests;

/// <summary>The synchronous wgpu waits end with an error when the callback does not come (needs a GPU adapter).</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class WgpuWaitTests
{
    /// <summary>
    /// Polling another device leaves the map pending, like a lost callback. Disposing the first device then fires the late
    /// callback, which must still find its target.
    /// </summary>
    [Fact]
    public void AMapThatNeverCompletesTimesOutAndSurvivesTheLateCallback()
    {
        using var other = GpuDevice.Create(null);
        using (var gpu = GpuDevice.Create(null))
        {
            var buffer = gpu.CreateBuffer("wait.test", 16, WGPU.WGPUBufferUsage_MapRead);
            Assert.False(WgpuUtil.MapReadSync(other.Instance, other.Device, buffer, 0, 16, out var message, limitSeconds: 0.2));
            Assert.Contains("wgpuBufferMapAsync timed out", message);
            WGPU.BufferRelease(buffer);
        }
        GC.Collect();
        Assert.Equal(0, other.ErrorCount);
    }
}
