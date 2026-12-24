using System.Runtime.InteropServices;

namespace ZEngine.Render;

/// <summary>
/// Keeps the probes of a scene lit while lights change (probe.realtime = 1, D22 real-time probes): a change starts an update
/// that is spread over probe.realtime_frames frames, then the picture glides to its result over as many. Without a change
/// nothing runs. Geometry (which probes there are, their validity, walls and AO, the voxels) is that of the baked volume.
/// </summary>
public sealed class RealtimeProbes : IDisposable
{
    /// <summary>GPU nanoseconds per surfel lit, ray gathered and probe smoothed (RTX 4090): only their ratio matters, it splits an update into even frames.</summary>
    private const double LightCost = 0.7;
    private const double RayCost = 0.2;
    private const double ProbeCost = 0.1;
    internal const double BrickCost = 0.3;

    /// <summary>All rays of a probe through the fog.</summary>
    internal const double FogCost = 40;

    private readonly VoxelGi _gi;
    private readonly ProbeVolume _volume;
    private readonly float _voxelSize;
    private readonly int _rays;
    private readonly List<VoxelGi.Work> _works = [];
    private readonly GpuSpanTimer? _timer;
    private VoxelGi.Work[] _plan = [];
    private double _planCost;
    private bool _hasBeams;
    private int _next;
    private int _done;
    private bool _isUpdating;

    /// <summary>The picture goes from the previous result to the current one.</summary>
    private bool _isGliding;
    private int _glideFrames;

    /// <param name="target">Holds <paramref name="volume"/> with writable textures.</param>
    public RealtimeProbes(GpuDevice gpu, Scene scene, RenderSettings settings, ProbeVolume volume, ProbeResources target, bool isTimed, TextWriter log)
    {
        _volume = volume;
        _voxelSize = settings.ProbeVoxelSize;
        _rays = settings.ProbeRealtimeRays;
        _gi = new VoxelGi(gpu, VoxelGi.Voxelize(scene, settings, settings.ProbeVoxelSize, log), volume, settings.ProbeRealtimeRays, log, target);
        if (isTimed && gpu.HasTimestamps)
            _timer = new GpuSpanTimer(gpu, ["gi"]);
        _gi.Prepare(scene, settings);
        Plan(settings);
        _gi.TraceAll();
        UpdateNow();
        log.WriteLine($"gi: real-time probes on: {_gi.ProbeCount} probes x {_gi.Rays} rays, {_gi.Voxels.Surfels.Length} surfels of {_gi.Voxels.Size:0.###} m, {_gi.VideoBytes >> 20} MiB");
    }

    /// <summary>GPU milliseconds of the last frame (0 while nothing changes), when timed.</summary>
    public double Milliseconds { get; private set; }

    /// <summary>An update is running or gliding into the picture.</summary>
    public bool IsBusy => _isUpdating || _isGliding;

    /// <summary>False when <paramref name="volume"/> or <paramref name="settings"/> need another instance; every other setting it depends on makes a new volume.</summary>
    public bool Fits(ProbeVolume volume, RenderSettings settings) => volume == _volume && settings.ProbeVoxelSize == _voxelSize && settings.ProbeRealtimeRays == _rays;

    /// <summary>Reads back the light of the last finished update (tests).</summary>
    public ProbeVolume Read() => _gi.Read();

    /// <summary>The probes have the light of the beam of a lamp (<see cref="Light.HasBeam"/>), so its glow is not needed.</summary>
    public bool HasBeam(string lamp)
    {
        // Every frame: foreach over the interface would allocate.
        for (var i = 0; i < _gi.Beams.Count; i++)
        {
            if (_gi.Beams[i].Name == lamp)
                return true;
        }
        return false;
    }

    private void Plan(RenderSettings settings)
    {
        _hasBeams = _gi.HasBeams;
        _plan = _gi.Plan(settings.ProbeBounces);
        _planCost = 0;
        foreach (var work in _plan)
            _planCost += work.Count * Cost(work.Stage);
    }

    /// <summary>Takes the lights, and the stages they need; false when all is as in the last update.</summary>
    private bool Prepare(Scene scene, RenderSettings settings, in GiFog fog)
    {
        if (!_gi.Prepare(scene, settings, fog))
            return false;
        if (_hasBeams != _gi.HasBeams)
            Plan(settings);
        return true;
    }

    /// <summary>Before the picture is drawn. <paramref name="isWhole"/>: a change is finished at once (headless runs, whose pictures must not depend on time).</summary>
    public void Update(Scene scene, RenderSettings settings, in GiFog fog, bool isWhole)
    {
        Milliseconds = 0;
        if (isWhole)
        {
            // An update that a live frame began goes on from its start.
            if (Prepare(scene, settings, fog) || IsBusy)
                UpdateNow();
            return;
        }
        var frames = Math.Max(settings.ProbeRealtimeFrames, 1);
        // It may run while the picture still glides to the result before: a light that changes all the time then moves evenly.
        if (!_isUpdating && Prepare(scene, settings, fog))
            (_next, _done, _isUpdating) = (0, 0, true);
        _works.Clear();
        if (_isUpdating)
            Advance(_planCost / frames);
        if (_isGliding)
        {
            _works.Add(_gi.Show(MathF.Min((float)++_glideFrames / frames, 1f)));
            _isGliding = _glideFrames < frames;
        }
        _gi.Submit(CollectionsMarshal.AsSpan(_works), _timer);
        // A new result replaces the one the picture glides from, so it waits for the end of the glide.
        if (_isUpdating && !_isGliding && _next == _plan.Length)
        {
            _gi.Publish();
            (_isUpdating, _isGliding, _glideFrames) = (false, true, 0);
        }
        if (_timer == null || _works.Count == 0)
            return;
        _timer.Read();
        Milliseconds = _timer.Milliseconds[0];
    }

    private void UpdateNow()
    {
        _gi.UpdateAll(_plan);
        _gi.Submit([_gi.Show(1f)]);
        (_isUpdating, _isGliding) = (false, false);
    }

    private double Cost(VoxelGi.Stage stage) => stage switch
    {
        VoxelGi.Stage.Light => LightCost,
        VoxelGi.Stage.Gather => RayCost * _gi.Rays,
        VoxelGi.Stage.Beams => BrickCost,
        VoxelGi.Stage.Fog => FogCost,
        _ => ProbeCost,
    };

    /// <summary>Takes the next works of the plan for <paramref name="budget"/>.</summary>
    private void Advance(double budget)
    {
        // The last work may run over; rounding never leaves a rest for one more frame. One place stays free for the glide.
        budget *= 1.0001;
        while (_next < _plan.Length && _works.Count < VoxelGi.MaxWorks - 1 && budget > 0)
        {
            var work = _plan[_next];
            var cost = Cost(work.Stage);
            var count = Math.Min((int)Math.Min(Math.Ceiling(budget / cost / 64) * 64, 1 << 20), work.Count - _done);
            _works.Add(work with { First = _done, Count = count });
            budget -= count * cost;
            _done += count;
            if (_done < work.Count)
                continue;
            _next++;
            _done = 0;
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _gi.Dispose();
    }
}
