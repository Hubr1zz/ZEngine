using System.Diagnostics;
using SDL;
using ZEngine.Core;
using ZEngine.Platform;
using ZEngine.Render;
using ZEngine.WebGPU;

namespace ZEngine.Runtime;

/// <summary>
/// The window and render target of a window run. Hidden runs (--hidden, and those a shell hides because a UI script drives
/// them) show no window: SDL input and the loop stay the same, but the picture goes to a texture
/// (<see cref="HiddenTarget"/>), at most <see cref="RunOptions.MaxFps"/> frames per second, and the run fails after
/// <see cref="RunOptions.MaxSeconds"/>. --show shows the window.
/// </summary>
public static class RunWindow
{
    /// <summary>How long a run may take to end by itself once its time is over, before the process is ended.</summary>
    private const double GraceSeconds = 10;

    private static Timer? _watchdog;

    public static bool Hidden { get; private set; }

    /// <summary>Says whether the run is hidden and starts its clock. A run that hangs, loading included, is ended by a timer.</summary>
    /// <param name="hidden">Whether the shell wants no window; --show overrules it.</param>
    public static void Start(RunOptions options, bool hidden)
    {
        Hidden = hidden && !options.Show;
        if (!Hidden)
            return;
        Deadline = Stopwatch.GetTimestamp() + (long)(options.MaxSeconds * Stopwatch.Frequency);
        Console.WriteLine($"hidden run: at most {options.MaxFps} frames per second and {options.MaxSeconds} s (--show opens the window)");
        _watchdog = new Timer(_ => End(options.MaxSeconds), null, TimeSpan.FromSeconds(options.MaxSeconds + GraceSeconds), Timeout.InfiniteTimeSpan);
    }

    /// <summary><see cref="Stopwatch"/> time at which a hidden run fails.</summary>
    public static long Deadline { get; private set; }

    public static Window Open(string title, RunOptions options) => new(title, options.Width, options.Height, Hidden);

    public static RenderTarget CreateTarget(GpuDevice gpu, Window window, RunOptions options)
    {
        if (Hidden)
            return new HiddenTarget(gpu, window.Input.Width, window.Input.Height, options);
        return new SurfaceTarget(gpu, window.Input.Width, window.Input.Height);
    }

    // The main thread may be stuck in a driver, where an orderly exit would wait for it.
    private static void End(int seconds)
    {
        Console.Error.WriteLine($"error: hidden run: still running {GraceSeconds} s after its {seconds} s; ended");
        Console.Error.Flush();
        Process.GetCurrentProcess().Kill();
    }
}

/// <summary>Texture target of a hidden window run. <see cref="EndFrame"/> waits like a display would, and ends the run when its time is over.</summary>
internal sealed unsafe class HiddenTarget(GpuDevice gpu, int width, int height, RunOptions options) : OffscreenTarget(gpu, width, height)
{
    private readonly GpuDevice _device = gpu;
    private readonly long _frameTicks = Stopwatch.Frequency / options.MaxFps;
    private long _next;

    public override void EndFrame()
    {
        if (Stopwatch.GetTimestamp() >= RunWindow.Deadline)
        {
            var path = Path.Combine(Path.GetFullPath(options.Out ?? "out"), "timeout.png");
            Save(path);
            throw new TimeoutException($"hidden run: not done after {options.MaxSeconds} s (--max-seconds); last picture: {path}");
        }
        base.EndFrame();
        var now = Stopwatch.GetTimestamp();
        if (_next > now)
            SDL3.SDL_DelayPrecise((ulong)((_next - now) * 1_000_000_000L / Stopwatch.Frequency));
        // A slow frame is not made up for by faster ones.
        _next = Math.Max(_next, now) + _frameTicks;
    }

    private void Save(string path)
    {
        using var readback = new Readback(_device, Width, Height);
        var encoder = WGPU.DeviceCreateCommandEncoder(_device.Device, null);
        readback.EncodeCopy(encoder, CurrentTexture);
        var commands = WGPU.CommandEncoderFinish(encoder, null);
        WGPU.QueueSubmit(_device.Queue, 1, &commands);
        WGPU.CommandBufferRelease(commands);
        WGPU.CommandEncoderRelease(encoder);
        readback.Read(IsBgra);
        PngWriter.Write(path, Width, Height, readback.Pixels);
    }
}
