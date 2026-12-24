using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace ZEngine.WebGPU;

/// <summary>Thin helpers over the generated bindings: string views and synchronous waits for async entry points.</summary>
public static unsafe class WgpuUtil
{
    /// <summary>How long the synchronous waits below give a callback. Far above any normal wait (milliseconds), below the hang limit of tools/check.ps1.</summary>
    public const double WaitLimitSeconds = 60;

    /// <summary>Null string view (WGPU_STRING_VIEW_INIT).</summary>
    // WGPU_STRLEN is SIZE_MAX, i.e. nuint.MaxValue.
    public static WGPUStringView NullString => new() { data = null, length = nuint.MaxValue };

    /// <summary>
    /// String view over UTF-8 bytes. The memory must stay fixed while the view is used:
    /// u8 literals (static data) are always safe; other spans must be pinned by the caller.
    /// </summary>
    public static WGPUStringView Str(ReadOnlySpan<byte> utf8)
    {
        return new WGPUStringView { data = (sbyte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(utf8)), length = (nuint)utf8.Length };
    }

    public static string ToManaged(WGPUStringView view)
    {
        if (view.data == null)
            return "";
        if (view.length == nuint.MaxValue)
            return Marshal.PtrToStringUTF8((nint)view.data) ?? "";
        return Encoding.UTF8.GetString((byte*)view.data, (int)view.length);
    }

    private sealed class Request
    {
        public bool Done;
        public nint Handle;
        public int Status;
        public string Message = "";
    }

    private static Request Resolve(void* userdata)
    {
        return (Request)GCHandle.FromIntPtr((nint)userdata).Target!;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAdapter(WGPURequestAdapterStatus status, WGPUAdapterImpl* adapter, WGPUStringView message, void* userdata1, void* userdata2)
    {
        var request = Resolve(userdata1);
        request.Status = (int)status;
        request.Handle = (nint)adapter;
        request.Message = ToManaged(message);
        request.Done = true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDevice(WGPURequestDeviceStatus status, WGPUDeviceImpl* device, WGPUStringView message, void* userdata1, void* userdata2)
    {
        var request = Resolve(userdata1);
        request.Status = (int)status;
        request.Handle = (nint)device;
        request.Message = ToManaged(message);
        request.Done = true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnMapped(WGPUMapAsyncStatus status, WGPUStringView message, void* userdata1, void* userdata2)
    {
        var request = Resolve(userdata1);
        request.Status = (int)status;
        request.Message = ToManaged(message);
        request.Done = true;
    }

    /// <summary>
    /// Pumps events until the callback of <paramref name="request"/> fires, then frees <paramref name="handle"/>. Past the
    /// limit the request counts as failed and the handle stays allocated: the callback can still come and needs its target.
    /// The limit covers a callback that never comes, not a native call that never returns (a driver deadlock).
    /// </summary>
    private static void Wait(Request request, GCHandle handle, string call, WGPUInstanceImpl* instance, WGPUDeviceImpl* device, double limitSeconds)
    {
        var started = Stopwatch.GetTimestamp();
        var spin = new SpinWait();
        while (true)
        {
            if (device != null)
                WGPU.DevicePoll(device, WGPU.WGPU_TRUE, null);
            WGPU.InstanceProcessEvents(instance);
            if (request.Done)
                break;
            if (Stopwatch.GetElapsedTime(started).TotalSeconds > limitSeconds)
            {
                request.Message = $"{call} timed out: no callback within {limitSeconds} s";
                return;
            }
            spin.SpinOnce();
        }
        handle.Free();
    }

    /// <summary>Requests an adapter and pumps instance events until the callback fires. Returns null on failure or past the limit.</summary>
    public static WGPUAdapterImpl* RequestAdapterSync(WGPUInstanceImpl* instance, WGPURequestAdapterOptions* options, out string message)
    {
        var request = new Request();
        var handle = GCHandle.Alloc(request);
        var callback = new WGPURequestAdapterCallbackInfo { mode = WGPUCallbackMode.AllowProcessEvents, callback = &OnAdapter, userdata1 = (void*)GCHandle.ToIntPtr(handle) };
        WGPU.InstanceRequestAdapter(instance, options, callback);
        Wait(request, handle, "wgpuInstanceRequestAdapter", instance, null, WaitLimitSeconds);
        message = request.Message;
        if (request.Status != (int)WGPURequestAdapterStatus.Success)
            return null;
        return (WGPUAdapterImpl*)request.Handle;
    }

    /// <summary>Requests a device and pumps instance events until the callback fires. Returns null on failure or past the limit.</summary>
    public static WGPUDeviceImpl* RequestDeviceSync(WGPUInstanceImpl* instance, WGPUAdapterImpl* adapter, WGPUDeviceDescriptor* descriptor, out string message)
    {
        var request = new Request();
        var handle = GCHandle.Alloc(request);
        var callback = new WGPURequestDeviceCallbackInfo { mode = WGPUCallbackMode.AllowProcessEvents, callback = &OnDevice, userdata1 = (void*)GCHandle.ToIntPtr(handle) };
        WGPU.AdapterRequestDevice(adapter, descriptor, callback);
        Wait(request, handle, "wgpuAdapterRequestDevice", instance, null, WaitLimitSeconds);
        message = request.Message;
        if (request.Status != (int)WGPURequestDeviceStatus.Success)
            return null;
        return (WGPUDeviceImpl*)request.Handle;
    }

    /// <summary>Maps a buffer for reading and blocks (wgpuDevicePoll with wait) until the map completes. Returns false on failure or past the limit.</summary>
    public static bool MapReadSync(WGPUInstanceImpl* instance, WGPUDeviceImpl* device, WGPUBufferImpl* buffer, nuint offset, nuint size, out string message, double limitSeconds = WaitLimitSeconds)
    {
        var request = new Request();
        var handle = GCHandle.Alloc(request);
        var callback = new WGPUBufferMapCallbackInfo { mode = WGPUCallbackMode.AllowProcessEvents, callback = &OnMapped, userdata1 = (void*)GCHandle.ToIntPtr(handle) };
        WGPU.BufferMapAsync(buffer, WGPU.WGPUMapMode_Read, offset, size, callback);
        Wait(request, handle, "wgpuBufferMapAsync", instance, device, limitSeconds);
        message = request.Message;
        return request.Status == (int)WGPUMapAsyncStatus.Success;
    }
}
