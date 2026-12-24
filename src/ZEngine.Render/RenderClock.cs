namespace ZEngine.Render;

/// <summary>
/// The time of the presentation effects (foliage wind, particles, shallow water, grass recovery). The host gives the
/// real seconds since the previous frame; without them every frame is 1/60 s, so headless runs and tests give the same
/// frames on every rerun. Effects with a fixed step (particles, water) run <see cref="Steps"/> steps of
/// 1/<see cref="StepsPerSecond"/> s per frame: none on a frame that came early, several after a slow one.
/// </summary>
public sealed class RenderClock
{
    public const int StepsPerSecond = 60;
    public const float StepSeconds = 1f / StepsPerSecond;
    /// <summary>Most fixed steps in one frame; time beyond them is dropped (a stall does not fast-forward the effects).</summary>
    public const int MaxStepsPerFrame = 4;
    /// <summary>Longest frame taken as is, in seconds (a bake or a breakpoint is not played back as a jump).</summary>
    public const double MaxFrameSeconds = 0.25;

    private long _fixedFrames;
    private double _realSeconds;
    private double _pending;
    private bool _started;

    /// <summary>Seconds at this frame (wind phase).</summary>
    public float Time { get; private set; }

    /// <summary>Seconds at the previous frame (motion vectors of swaying foliage).</summary>
    public float PrevTime { get; private set; }

    /// <summary>Length of this frame in seconds; 1/60 without a host time.</summary>
    public float FrameSeconds { get; private set; } = StepSeconds;

    /// <summary>Fixed steps to run this frame: 1 without a host time, otherwise 0 to <see cref="MaxStepsPerFrame"/>.</summary>
    public int Steps { get; private set; } = 1;

    /// <summary>Starts a frame. <paramref name="elapsedSeconds"/>: real time since the previous frame, null = a fixed 1/60 s.</summary>
    public void Advance(double? elapsedSeconds)
    {
        PrevTime = Time;
        if (elapsedSeconds is not { } elapsed)
        {
            // The first frame is at time 0; the frame count stays an integer so long fixed runs keep exact times.
            if (_started)
                _fixedFrames++;
            _started = true;
            FrameSeconds = StepSeconds;
            Steps = 1;
            Time = Now();
            return;
        }
        _started = true;
        if (!double.IsFinite(elapsed))
            elapsed = 0;
        elapsed = Math.Clamp(elapsed, 0, MaxFrameSeconds);
        _realSeconds += elapsed;
        _pending += elapsed;
        var steps = (int)(_pending * StepsPerSecond);
        if (steps > MaxStepsPerFrame)
        {
            steps = MaxStepsPerFrame;
            _pending = 0;
        }
        else
            _pending -= steps / (double)StepsPerSecond;
        FrameSeconds = (float)elapsed;
        Steps = steps;
        Time = Now();
    }

    private float Now()
    {
        if (_realSeconds == 0)
            return _fixedFrames / 60f;
        return (float)(_fixedFrames / 60.0 + _realSeconds);
    }
}
