namespace ZEngine.Tests;

/// <summary>
/// Every test class that creates a <see cref="Render.GpuDevice"/> joins this collection, so GPU tests run one at a time.
/// Creating and destroying devices in parallel deadlocked in the NVIDIA driver (stacks in docs/离线测试与检查入口.md, section 4):
/// the exiting WGL thread of wgpu's OpenGL backend holds the Windows loader lock and spins until a driver thread ends, that
/// thread waits for a driver lock, and the test thread creating a Vulkan device waits for the loader lock. GpuDevice no
/// longer loads the OpenGL backend, which removes the known case; running one at a time also covers other threads that exit.
/// </summary>
[CollectionDefinition(Name)]
public sealed class GpuCollection
{
    public const string Name = "Gpu";
}
