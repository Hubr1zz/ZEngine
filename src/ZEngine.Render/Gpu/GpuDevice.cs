using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>Win32 handles for creating a window surface.</summary>
public readonly record struct SurfaceSource(nint Hwnd, nint HInstance);

/// <summary>Thrown when no adapter or device can be created (no usable GPU).</summary>
public sealed class GpuUnavailableException(string message) : Exception(message);

/// <summary>WGSL compile error, with the position mapped back to the included shader file (<see cref="ShaderLibrary.MapLocation"/>).</summary>
public sealed class ShaderCompileException(string label, string? file, int line, int column, string error) : InvalidOperationException(Format(label, file, line, column, error))
{
    /// <summary>Shader file the error is in, or null when unknown (generated code, no position in the message).</summary>
    public string? File { get; } = file;

    /// <summary>1-based line in <see cref="File"/>; 0 when unknown.</summary>
    public int Line { get; } = line;

    public int Column { get; } = column;

    /// <summary>The wgpu error text as reported.</summary>
    public string Error { get; } = error;

    private static string Format(string label, string? file, int line, int column, string error)
    {
        if (file == null)
            return $"wgpu error while creating shader '{label}': {error}";
        return $"{file}:{line}:{column}: wgpu error while creating shader '{label}': {error}";
    }
}

/// <summary>
/// WebGPU instance, high-performance adapter, device and queue; optionally a window surface.
/// Uncaptured device errors are written to stderr and counted (<see cref="ErrorCount"/>).
/// </summary>
public sealed unsafe class GpuDevice : IDisposable
{
    private GCHandle _self;
    private int _errorCount;
#if DEBUG
    private int _toleratedErrors;
#endif

    private GpuDevice()
    {
        _self = GCHandle.Alloc(this);
    }

    public WGPUInstanceImpl* Instance { get; private set; }

    public WGPUAdapterImpl* Adapter { get; private set; }

    public WGPUDeviceImpl* Device { get; private set; }

    public WGPUQueueImpl* Queue { get; private set; }

    /// <summary>Null for headless devices.</summary>
    public WGPUSurfaceImpl* Surface { get; private set; }

    public string AdapterName { get; private set; } = "";

    public string BackendName { get; private set; } = "";

    public int ErrorCount => Volatile.Read(ref _errorCount);

    /// <summary><see cref="ErrorCount"/> minus the errors hot reload caused and handled (<see cref="TolerateErrorsSince"/>).</summary>
#if DEBUG
    public int UnexpectedErrorCount => ErrorCount - _toleratedErrors;

    /// <summary>While set, every <see cref="CreateShader"/> appends (label, assembled source) here (hot reload dependency tracking).</summary>
    public List<(string Label, string Source)>? ShaderLog { get; set; }

    /// <summary>Marks the errors since <paramref name="errorsBefore"/> as handled (a failed hot reload keeps the previous version).</summary>
    public void TolerateErrorsSince(int errorsBefore) => _toleratedErrors += ErrorCount - errorsBefore;
#else
    public int UnexpectedErrorCount => ErrorCount;
#endif

    public string LastError { get; private set; } = "";

    /// <summary>True when the adapter supports timestamp queries; the feature is then enabled on the device.</summary>
    public bool HasTimestamps { get; private set; }

    /// <summary>
    /// True when the adapter supports texture-formats-tier1 (r8unorm and other formats as storage textures); the feature
    /// is then enabled on the device. The small-radius AO pass writes R8 only with it, R32Float otherwise.
    /// </summary>
    public bool HasTier1Formats { get; private set; }

    /// <summary>Creates instance, adapter (high performance, compatible with the surface if given) and device.</summary>
    public static GpuDevice Create(SurfaceSource? surface)
    {
        var gpu = new GpuDevice();
        try
        {
            gpu.Initialize(surface);
            return gpu;
        }
        catch
        {
            gpu.Dispose();
            throw;
        }
    }

    /// <summary>Environment variable that restricts the backend for tests on one API: vulkan, dx12 or metal (unset = primary backends).</summary>
    public const string BackendVariable = "ZENGINE_GPU_BACKEND";

    private static ulong BackendsFromEnvironment()
    {
        var name = Environment.GetEnvironmentVariable(BackendVariable);
        if (string.IsNullOrEmpty(name))
            return WGPU.WGPUInstanceBackend_Primary;
        return name.ToLowerInvariant() switch
        {
            "vulkan" => WGPU.WGPUInstanceBackend_Vulkan,
            "dx12" => WGPU.WGPUInstanceBackend_DX12,
            "metal" => WGPU.WGPUInstanceBackend_Metal,
            _ => throw new GpuUnavailableException($"{BackendVariable}={name}: expected vulkan, dx12 or metal"),
        };
    }

    private void Initialize(SurfaceSource? surface)
    {
        WGPU.SetLogCallback(&OnLog, null);
        WGPU.SetLogLevel(WGPULogLevel.Warn);

        // Instance flags without ValidationIndirectCall (wgpu's default): that validation runs a compute dispatch plus
        // barriers before every render pass with indirect draws, 0.012 ms per pass on the dev machine (S5: shadow passes
        // 0.336 -> 0.219 ms over 10 layers). It also patches first_instance into SV_InstanceID on DX12, which the engine
        // does not need: mesh instance slots come in through an instance-step vertex attribute (which every backend
        // offsets by first_instance), never through instance_index. Engine-made indirect arguments are bounded by
        // construction (count <= capacity, first instance + count inside the view's visible region, base vertex and
        // first index from pool allocations), so the check guards nothing here. docs/S5GPU驱动.md, AI 代定.
        // Primary backends only (Vulkan, DX12): the engine never runs on OpenGL, and its WGL thread causes the loader-lock
        // deadlock described at tests/ZEngine.Tests/GpuCollection.cs when devices are created and destroyed in parallel.
        var extras = new WGPUInstanceExtras { chain = new WGPUChainedStruct { sType = (WGPUSType)WGPUNativeSType.WGPUSType_InstanceExtras }, backends = BackendsFromEnvironment(), flags = WGPU.WGPUInstanceFlag_Empty };
        var instanceDescriptor = new WGPUInstanceDescriptor { nextInChain = &extras.chain };
        Instance = WGPU.CreateInstance(&instanceDescriptor);
        if (Instance == null)
            throw new GpuUnavailableException("wgpuCreateInstance failed");

        if (surface is { } source)
        {
            var hwndSource = new WGPUSurfaceSourceWindowsHWND
            {
                chain = new WGPUChainedStruct { sType = WGPUSType.SurfaceSourceWindowsHWND },
                hinstance = (void*)source.HInstance,
                hwnd = (void*)source.Hwnd,
            };
            var surfaceDescriptor = new WGPUSurfaceDescriptor { nextInChain = &hwndSource.chain, label = WgpuUtil.Str("window"u8) };
            Surface = WGPU.InstanceCreateSurface(Instance, &surfaceDescriptor);
            if (Surface == null)
                throw new GpuUnavailableException("wgpuInstanceCreateSurface failed");
        }

        var adapterOptions = new WGPURequestAdapterOptions { powerPreference = WGPUPowerPreference.HighPerformance, compatibleSurface = Surface };
        Adapter = WgpuUtil.RequestAdapterSync(Instance, &adapterOptions, out var adapterMessage);
        if (Adapter == null)
            throw new GpuUnavailableException($"no GPU adapter available: {adapterMessage}");

        WGPUAdapterInfo info;
        if (WGPU.AdapterGetInfo(Adapter, &info) == WGPUStatus.Success)
        {
            AdapterName = WgpuUtil.ToManaged(info.device);
            BackendName = info.backendType.ToString();
            WGPU.AdapterInfoFreeMembers(info);
        }

        if (WGPU.AdapterHasFeature(Adapter, WGPUFeatureName.IndirectFirstInstance) == 0)
            throw new GpuUnavailableException("需要 indirect-first-instance（作者 12-20 已定放弃 GL/WebGL）");
        HasTimestamps = WGPU.AdapterHasFeature(Adapter, WGPUFeatureName.TimestampQuery) != 0;
        HasTier1Formats = WGPU.AdapterHasFeature(Adapter, WGPUFeatureName.TextureFormatsTier1) != 0;
        var features = stackalloc WGPUFeatureName[3];
        var featureCount = 0u;
        features[featureCount++] = WGPUFeatureName.IndirectFirstInstance;
        if (HasTimestamps)
            features[featureCount++] = WGPUFeatureName.TimestampQuery;
        if (HasTier1Formats)
            features[featureCount++] = WGPUFeatureName.TextureFormatsTier1;
        var deviceDescriptor = new WGPUDeviceDescriptor
        {
            label = WgpuUtil.Str("zengine"u8),
            requiredFeatureCount = featureCount,
            requiredFeatures = features,
            defaultQueue = new WGPUQueueDescriptor { label = WgpuUtil.Str("main"u8) },
            deviceLostCallbackInfo = new WGPUDeviceLostCallbackInfo { mode = WGPUCallbackMode.AllowSpontaneous, callback = &OnDeviceLost, userdata1 = (void*)GCHandle.ToIntPtr(_self) },
            uncapturedErrorCallbackInfo = new WGPUUncapturedErrorCallbackInfo { callback = &OnUncapturedError, userdata1 = (void*)GCHandle.ToIntPtr(_self) },
        };
        Device = WgpuUtil.RequestDeviceSync(Instance, Adapter, &deviceDescriptor, out var deviceMessage);
        if (Device == null)
            throw new GpuUnavailableException($"device creation failed: {deviceMessage}");
        Queue = WGPU.DeviceGetQueue(Device);
        var limits = new WGPULimits();
        if (WGPU.DeviceGetLimits(Device, &limits) == WGPUStatus.Success)
        {
            MaxBufferSize = limits.maxBufferSize;
            MaxStorageBindingSize = limits.maxStorageBufferBindingSize;
        }
    }

    /// <summary>The device's maxBufferSize (256 MiB with the default limits the engine requests).</summary>
    public ulong MaxBufferSize { get; private set; } = 256UL << 20;

    /// <summary>The device's maxStorageBufferBindingSize (128 MiB with the default limits).</summary>
    public ulong MaxStorageBindingSize { get; private set; } = 128UL << 20;

    private void RecordError(string text)
    {
        LastError = text;
        Interlocked.Increment(ref _errorCount);
        Console.Error.WriteLine(text);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnUncapturedError(WGPUDeviceImpl** device, WGPUErrorType type, WGPUStringView message, void* userdata1, void* userdata2)
    {
        var gpu = (GpuDevice)GCHandle.FromIntPtr((nint)userdata1).Target!;
        gpu.RecordError($"wgpu error ({type}): {WgpuUtil.ToManaged(message)}");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDeviceLost(WGPUDeviceImpl** device, WGPUDeviceLostReason reason, WGPUStringView message, void* userdata1, void* userdata2)
    {
        if (reason == WGPUDeviceLostReason.Destroyed || reason == WGPUDeviceLostReason.CallbackCancelled)
            return;
        var gpu = (GpuDevice)GCHandle.FromIntPtr((nint)userdata1).Target!;
        gpu.RecordError($"wgpu device lost ({reason}): {WgpuUtil.ToManaged(message)}");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnLog(WGPULogLevel level, WGPUStringView message, void* userdata)
    {
        Console.Error.WriteLine($"wgpu {level}: {WgpuUtil.ToManaged(message)}");
    }

    // ---- resource helpers ---------------------------------------------------------------

    public WGPUBufferImpl* CreateBuffer(string label, ulong size, ulong usage)
    {
        var bytes = Encoding.UTF8.GetBytes(label);
        fixed (byte* labelPtr = bytes)
        {
            // Buffer sizes must be multiples of 4 for queue writes.
            var descriptor = new WGPUBufferDescriptor { label = new WGPUStringView { data = (sbyte*)labelPtr, length = (nuint)bytes.Length }, size = (size + 3) & ~3UL, usage = usage | WGPU.WGPUBufferUsage_CopyDst };
            return WGPU.DeviceCreateBuffer(Device, &descriptor);
        }
    }

    public WGPUBufferImpl* CreateBuffer<T>(string label, ReadOnlySpan<T> data, ulong usage) where T : unmanaged
    {
        var size = (ulong)(data.Length * sizeof(T));
        var buffer = CreateBuffer(label, Math.Max(size, 16UL), usage);
        Write(buffer, 0, data);
        return buffer;
    }

    public void Write<T>(WGPUBufferImpl* buffer, ulong offset, ReadOnlySpan<T> data) where T : unmanaged
    {
        // All uploaded element types are made of 4-byte fields, so the size is a multiple of 4 as WebGPU requires.
        var size = (nuint)(data.Length * sizeof(T));
        if (size == 0)
            return;
        fixed (T* pointer = data)
            WGPU.QueueWriteBuffer(Queue, buffer, offset, pointer, size);
    }

    public void Write<T>(WGPUBufferImpl* buffer, in T value) where T : unmanaged
    {
        fixed (T* pointer = &value)
            WGPU.QueueWriteBuffer(Queue, buffer, 0, pointer, (nuint)sizeof(T));
    }

    public WGPUShaderModuleImpl* CreateShader(string label, string wgsl)
    {
        var labelBytes = Encoding.UTF8.GetBytes(label);
        var codeBytes = Encoding.UTF8.GetBytes(wgsl);
        fixed (byte* labelPtr = labelBytes)
        fixed (byte* codePtr = codeBytes)
        {
            var source = new WGPUShaderSourceWGSL
            {
                chain = new WGPUChainedStruct { sType = WGPUSType.ShaderSourceWGSL },
                code = new WGPUStringView { data = (sbyte*)codePtr, length = (nuint)codeBytes.Length },
            };
            var descriptor = new WGPUShaderModuleDescriptor { nextInChain = &source.chain, label = new WGPUStringView { data = (sbyte*)labelPtr, length = (nuint)labelBytes.Length } };
            var errors = ErrorCount;
            var module = WGPU.DeviceCreateShaderModule(Device, &descriptor);
            if (ErrorCount != errors)
            {
                var (file, line, column) = ShaderLibrary.MapLocation(wgsl, LastError);
                throw new ShaderCompileException(label, file, line, column, LastError);
            }
#if DEBUG
            ShaderLog?.Add((label, wgsl));
#endif
            return module;
        }
    }

    /// <summary>
    /// Throws when the uncaptured-error callback fired since <paramref name="errorsBefore"/>. Used at setup so invalid
    /// objects are never used afterwards (wgpu-native may abort the process when handed invalid objects).
    /// </summary>
    public void ThrowIfNewErrors(int errorsBefore, string what)
    {
        if (ErrorCount == errorsBefore)
            return;
        throw new InvalidOperationException($"wgpu error while creating {what}: {LastError}");
    }

    public void Dispose()
    {
        if (Queue != null)
            WGPU.QueueRelease(Queue);
        if (Device != null)
            WGPU.DeviceRelease(Device);
        if (Adapter != null)
            WGPU.AdapterRelease(Adapter);
        if (Surface != null)
            WGPU.SurfaceRelease(Surface);
        if (Instance != null)
            WGPU.InstanceRelease(Instance);
        Queue = null;
        Device = null;
        Adapter = null;
        Surface = null;
        Instance = null;
        if (_self.IsAllocated)
            _self.Free();
    }
}
