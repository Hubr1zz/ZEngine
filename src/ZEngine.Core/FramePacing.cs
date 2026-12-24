namespace ZEngine.Core;

/// <summary>
/// How long the window loop waits for events before the next iteration (docs/性能与资源设计.md, section 2), so a loop that
/// cannot present does not spin a core.
/// </summary>
public static class FramePacing
{
    /// <summary>Wait while the window is minimized: nothing is drawn, only events need handling.</summary>
    public const int MinimizedWaitMs = 100;

    /// <summary>Wait after a frame that was not presented (lost or outdated swap chain) before trying again.</summary>
    public const int FailedFrameWaitMs = 10;

    /// <summary>Milliseconds to wait for events; 0 = only poll.</summary>
    public static int IdleWaitMs(bool minimized, bool lastFrameRendered)
    {
        if (minimized)
            return MinimizedWaitMs;
        if (!lastFrameRendered)
            return FailedFrameWaitMs;
        return 0;
    }
}
