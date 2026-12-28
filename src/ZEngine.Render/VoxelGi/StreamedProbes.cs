using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace ZEngine.Render;

/// <summary>
/// The indirect light of a streamed world where its lights are not as they were baked (probe.realtime = 1, D22 "流式世界的实时更新").
/// Inside the <see cref="GiWindow"/> around the camera the picture shows the baked probes plus what the changed lights give
/// now, less what they gave when baked (probe_delta.wgsl), and the same for what moving things (<see cref="GiObject"/>) take
/// away and give; where nothing has changed it is exactly the bake, and nothing but the rays of new probes is computed.
/// Spread over frames like <see cref="RealtimeProbes"/>. Before the window moves, the change fades out where it leaves, so nothing jumps.
/// What it needs on the GPU is made when the window is first placed (<see cref="GiWindow.IsWanted"/>).
/// </summary>
public sealed class StreamedProbes : IDisposable
{
    /// <summary>GPU nanoseconds (RTX 4090): only their ratio matters, it splits the work into even frames.</summary>
    private const double LightCost = 0.7;
    private const double RayCost = 0.2;
    private const double MeetCost = 0.15;
    private const double ProbeCost = 0.1;
    private const double TraceCost = 5;

    /// <summary>What new probes may take of a frame (ns); a ray that only goes on where it left the old window counts as a part of one.</summary>
    private const double TraceBudget = 1.0e6;
    private const double MoreShare = 0.4;

    /// <summary>What a dispatch takes at least: each waits for the one before.</summary>
    private const double DispatchCost = 3e4;

    /// <summary>Tiles traced by one submit when everything is done at once: long ones would hit the driver's time limit.</summary>
    private const int TilesAtOnce = 16;

    private enum Rays : byte
    {
        Known,

        /// <summary>Those that hit nothing go on into the new part of the window.</summary>
        More,
        All,
    }

    private readonly GiWindow _window;
    private readonly ProbeWindow _picture;
    private readonly ProbeResources _target;
    private readonly GpuDevice _gpu;
    private readonly TextWriter _log;
    private readonly GpuSpanTimer? _timer;

    /// <summary>Null until the light is asked for.</summary>
    private VoxelGi? _gi;
    private readonly List<VoxelGi.Work> _plan = [];
    private readonly List<VoxelGi.Work> _works = [];

    /// <summary>AO, validity, rows and walls of the picture's window, tile after tile as they are uploaded.</summary>
    private readonly byte[] _aux = new byte[BoxWindow.Tiles * ProbeWindow.AuxBytesPerTile];

    // By the place of a tile.
    private readonly Rays[] _rays = new Rays[BoxWindow.Tiles];
    private readonly bool[] _isOld = new bool[BoxWindow.Tiles];

    private readonly uint[] _info = new uint[VoxelGi.WindowProbes];
    private readonly uint[] _tracedList = new uint[GiWindow.ProbesPerTile * 3];
    private readonly uint[] _interpolatedList = new uint[GiWindow.ProbesPerTile];

    private VoxelGi.Placement _place;
    private bool _isPlaced;
    private (int X, int Y, int Z) _next;
    private double _planCost;
    private int _planNext;
    private int _planDone;
    private int _forgotten;
    private int _toForget;
    private int _glideFrames;

    /// <summary>The probes, or what their rays hit, are others than in the last update.</summary>
    private bool _isStale;
    private bool _isUpdating;
    private bool _isGliding;
    private bool _isLeaving;

    /// <summary>The running update, the last one, and the result in the picture have light in them.</summary>
    private bool _isNextLit;
    private bool _isLit;
    private bool _isShown;

    /// <summary>How much of the beams of which lamps are in the result the picture glides from, in the one it glides to, and in the running update.</summary>
    private readonly List<(string Name, float Share)> _beamsBefore = [];
    private readonly List<(string Name, float Share)> _beamsNow = [];
    private readonly List<(string Name, float Share)> _beamsNext = [];
    private float _glide = 1f;

    /// <summary>Baked probes were written over what the picture shows.</summary>
    private bool _isDirty;

    /// <param name="picture">The window whose textures <paramref name="target"/> holds.</param>
    public StreamedProbes(GpuDevice gpu, GiWindow window, ProbeWindow picture, ProbeResources target, TextWriter log)
    {
        _gpu = gpu;
        _log = log;
        _window = window;
        _picture = picture;
        _target = target;
        if (gpu.HasTimestamps)
            _timer = new GpuSpanTimer(gpu, ["gi"]);
    }

    private VoxelGi Gi => _gi ??= Make();

    private VoxelGi Make()
    {
        var started = Stopwatch.GetTimestamp();
        var gi = new VoxelGi(_gpu, _window, _target, _log);
        _log.WriteLine($"gi: real-time probes on around the camera: {gi.Rays} rays, {_window.VoxelSize:0.###} m voxels, {gi.VideoBytes >> 20} MiB, made in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
        return gi;
    }

    /// <summary>GPU milliseconds of the last frame, when timed.</summary>
    public double Milliseconds { get; private set; }

    public long VideoBytes => _gi?.VideoBytes ?? 0;

    /// <summary>Something is still on its way into the picture; never while the light is not asked for.</summary>
    public bool IsBusy => _window.IsWanted && (_isUpdating || _isGliding || _isLeaving || _isStale || !_isPlaced || !_window.IsComplete || HasRays);

    private bool HasRays => _rays.AsSpan().ContainsAnyExcept(Rays.Known);

    /// <summary>What the picture sees (tests), <see cref="ProbeResources.Read"/>.</summary>
    public (Half[] Sh, byte[] Aux) Read() => _target.Read();

    /// <summary>How much of the beam of a lamp (<see cref="Light.HasBeam"/>) the probes in the picture have, 0..1; for the rest it needs its glow.</summary>
    public float BeamShare(string lamp) => ShareOf(_beamsBefore, lamp) * (1f - _glide) + ShareOf(_beamsNow, lamp) * _glide;

    private static float ShareOf(List<(string Name, float Share)> beams, string lamp)
    {
        foreach (var (name, share) in beams)
        {
            if (name == lamp)
                return share;
        }
        return 0f;
    }

    private static void Copy(IReadOnlyList<(string Name, float Share)> from, List<(string Name, float Share)> to)
    {
        to.Clear();
        for (var i = 0; i < from.Count; i++)
            to.Add(from[i]);
    }

    /// <summary>The picture has the beams of the last update at once.</summary>
    private void ShowBeams()
    {
        Copy(Gi.Beams, _beamsNow);
        _glide = 1f;
    }

    /// <summary>A tile of the picture's window was uploaded.</summary>
    /// <param name="aux">As in <see cref="ProbeResources.WriteTile"/>.</param>
    internal void TakeProbes((int X, int Y, int Z) tile, ReadOnlySpan<byte> aux)
    {
        aux.CopyTo(_aux.AsSpan(BoxWindow.Place(tile) * ProbeWindow.AuxBytesPerTile));
        _isDirty = true;
        for (var i = 0; i < 8; i++)
        {
            var part = (tile.X * 2 + (i & 1), tile.Y * 2 + (i >> 1 & 1), tile.Z * 2 + (i >> 2));
            if (_window.Covers(part))
                _isOld[BoxWindow.Place(part)] = true;
        }
    }

    /// <summary>The voxels of a tile of the window, joined for its place.</summary>
    /// <returns>Bytes sent to the GPU.</returns>
    internal int TakeVoxels((int X, int Y, int Z) tile, VoxelTop top) => Gi.WriteTop(BoxWindow.Place(tile), top);

    /// <summary>Once per frame before the picture is drawn, after the tiles were taken. <paramref name="isWhole"/>: finished at once (headless runs, whose pictures must not depend on time).</summary>
    public void Update(Scene scene, RenderSettings settings, in GiFog fog, Vector3 camera, bool isWhole, bool isTimed)
    {
        Milliseconds = 0;
        if (!_window.IsPlaced)
            return;
        _works.Clear();
        if (!_isPlaced || _window.First != _place.First)
            Move();
        if (_place.PictureFirst != _picture.First)
            Place(_place with { PictureFirst = _picture.First });
        if (_window.IsComplete)
        {
            TakeInfo();
            if (isWhole)
            {
                Finish(scene, settings, fog);
                return;
            }
            Advance(scene, settings, fog, camera);
        }
        // Also while the voxels of the new part are loading.
        if (_isDirty && _isShown && !_isGliding)
            _works.Add(Gi.Show(1f));
        if (_works.Count == 0)
            return;
        _isDirty = false;
        var timer = isTimed ? _timer : null;
        Gi.Submit(CollectionsMarshal.AsSpan(_works), timer);
        if (_isGliding && _glideFrames >= Frames(settings))
            (_isGliding, _isShown) = (false, _isLit);
        if (timer == null)
            return;
        timer.Read();
        Milliseconds = timer.Milliseconds[0];
    }

    private static int Frames(RenderSettings settings) => Math.Max(settings.ProbeRealtimeFrames, 1);

    private void Place(in VoxelGi.Placement placement)
    {
        _place = placement;
        Gi.Place(placement);
    }

    /// <summary>The window has moved.</summary>
    private void Move()
    {
        var isReleased = _isPlaced && _isLeaving && _window.First == _next;
        if (_isPlaced && !isReleased && _isShown)
        {
            // It went away at once: back to the bake there, with the places as they were.
            Place(_place with { Before = default, Now = default });
            Gi.Submit([Gi.Show(1f)]);
        }
        var kept = isReleased ? _place.Kept : default;
        for (var i = 0; i < BoxWindow.Tiles; i++)
        {
            var tile = Tile(_window.First, i);
            var place = BoxWindow.Place(tile);
            if (kept.Contains(tile))
            {
                // A second move before its rays went on: they are not known up to the edge of what is kept now.
                _rays[place] = _rays[place] == Rays.Known ? Rays.More : Rays.All;
                continue;
            }
            _isOld[place] = true;
            _rays[place] = Rays.All;
        }
        if (!isReleased)
        {
            (_isLit, _isShown, _isGliding, _glide) = (false, false, false, 1f);
            _beamsNow.Clear();
        }
        (_isLeaving, _isUpdating, _isPlaced, _isStale) = (false, false, true, true);
        Place(new VoxelGi.Placement(_window.First, _picture.First, kept, isReleased ? _place.Before : default, isReleased ? _place.Now : default));
    }

    private static (int X, int Y, int Z) Tile((int X, int Y, int Z) first, int i) => (first.X + i % BoxWindow.Side, first.Y + i / BoxWindow.Side % BoxWindow.Levels, first.Z + i / (BoxWindow.Side * BoxWindow.Levels));

    /// <summary>Lists the probes of tiles whose baked ones are new.</summary>
    private void TakeInfo()
    {
        var isChanged = false;
        for (var i = 0; i < BoxWindow.Tiles; i++)
        {
            var tile = Tile(_window.First, i);
            var place = BoxWindow.Place(tile);
            if (!_isOld[place])
                continue;
            _isOld[place] = false;
            isChanged |= TakeInfo(tile, place);
        }
        if (!isChanged)
            return;
        Gi.WriteProbeInfo(_info);
        _isStale = true;
        // What was gathered so far belongs to other probes.
        if (_planNext < _plan.Count)
            _isUpdating = false;
    }

    private bool TakeInfo((int X, int Y, int Z) tile, int place)
    {
        const int cells = GiWindow.TileCells;
        const int large = ProbeWindow.TileCells;
        var parent = (X: tile.X >> 1, Y: tile.Y >> 1, Z: tile.Z >> 1);
        var isLoaded = _picture.IsLoaded(parent);
        var aux = _aux.AsSpan(BoxWindow.Place(parent) * ProbeWindow.AuxBytesPerTile, ProbeWindow.AuxBytesPerTile);
        var walls = MemoryMarshal.Cast<byte, uint>(aux[(ProbeWindow.ProbesPerTile * ProbeVolume.AuxBytes)..]);
        var (x0, y0, z0) = _window.Texel(tile);
        var (traced, interpolated, isChanged) = (0, 0, false);
        Array.Fill(_interpolatedList, VoxelGi.NoProbe);
        for (var i = 0; i < GiWindow.ProbesPerTile; i++)
        {
            var (x, y, z) = (i % cells, i / cells % cells, i / (cells * cells));
            var source = x + (tile.X & 1) * cells + large * (y + (tile.Y & 1) * cells + large * (z + (tile.Z & 1) * cells));
            var index = x0 + x + BoxWindow.Side * cells * (y0 + y + BoxWindow.Levels * cells * (z0 + z));
            var validity = isLoaded ? aux[source * ProbeVolume.AuxBytes + 1] : 0;
            // ProbeResources.Validity: 255 less twice the level, and one less when interpolated (bit 30 here; only compared).
            var rest = byte.MaxValue - validity;
            var info = validity > 127 ? walls[source] & 0x3FFFFFFF | (uint)(rest & 1) << 30 | 1u << 31 : 0u;
            isChanged |= _info[index] != info;
            _info[index] = info;
            if (info == 0)
                continue;
            if ((rest & 1) != 0)
            {
                _interpolatedList[interpolated++] = (uint)index | (uint)(rest >> 1) << 30;
                continue;
            }
            var position = new Vector3(tile.X * cells + x, tile.Y * cells + y, tile.Z * cells + z) * _window.Spacing;
            VoxelGi.PackProbe(ProbeBaker.ProbeRotation(position, _window.Spacing), index, _tracedList.AsSpan(traced++ * 3, 3));
        }
        // The places of a tile that has moved are others, even if they look the same.
        if (!isChanged && _rays[place] != Rays.All)
            return false;
        _rays[place] = traced > 0 ? Rays.All : Rays.Known;
        Gi.WriteProbeList(place, _tracedList.AsSpan(0, traced * 3), _interpolatedList);
        return true;
    }

    /// <summary>Everything now: rays, light, and the picture without gliding.</summary>
    private void Finish(Scene scene, RenderSettings settings, in GiFog fog)
    {
        while (HasRays)
        {
            _works.Clear();
            AddRays(double.MaxValue, TilesAtOnce);
            Gi.Submit(CollectionsMarshal.AsSpan(_works));
        }
        // Something a live frame began goes on from its start.
        var isBusy = _isUpdating || _isGliding || _isLeaving;
        var isNew = Gi.PrepareChanges(scene, settings, fog, _isStale || isBusy, out var isEmpty);
        (_isUpdating, _isGliding, _isLeaving, _isStale) = (false, false, false, false);
        ShowBeams();
        if (isNew && (!isEmpty || _isShown || isBusy))
        {
            Gi.PlanWindow(settings.ProbeBounces, _plan);
            Gi.UpdateAll(CollectionsMarshal.AsSpan(_plan));
            (_isLit, _isShown, _isDirty) = (!isEmpty, true, true);
            var box = VoxelGi.TileBox.Window(_window.First);
            Place(_place with { Before = box, Now = box });
        }
        if (_isDirty && _isShown)
            Gi.Submit([Gi.Show(1f)]);
        (_isDirty, _isShown) = (false, _isLit);
    }

    private void Advance(Scene scene, RenderSettings settings, in GiFog fog, Vector3 camera)
    {
        var frames = Frames(settings);
        // A result that is done replaces the one the picture glides from, so it waits for the end of the glide.
        if (_isUpdating && !_isGliding && _planNext == _plan.Count)
        {
            (_isUpdating, _isLit) = (false, _isNextLit);
            Glide(VoxelGi.TileBox.Window(_window.First));
            Copy(_beamsNext, _beamsNow);
        }
        if (!_isUpdating && !_isGliding && !_isLeaving && _window.Target(camera) is var next && next != _window.First)
            Leave(next);
        // New rays would hit what is about to leave, so they wait for the move, and so does new light.
        if (HasRays && !_isLeaving)
            AddRays(TraceBudget, VoxelGi.MaxWorks / 2);
        else if (!_isUpdating && !_isLeaving && _window.Target(camera) == _window.First)
            Start(scene, settings, fog);
        if (_isUpdating)
            AddUpdate(_planCost / frames);
        if (_isLeaving && _forgotten < _toForget)
        {
            var count = Math.Min((_toForget / frames + 63) / 64 * 64, _toForget - _forgotten);
            _works.Add(VoxelGi.Forget(_forgotten, count));
            _forgotten += count;
        }
        if (_isGliding)
        {
            _glide = MathF.Min((float)++_glideFrames / frames, 1f);
            _works.Add(Gi.Show(_glide));
        }
        if (_isLeaving && _forgotten == _toForget && (!_isGliding || _glideFrames >= frames))
            _window.Release(_next);
    }

    private void Start(Scene scene, RenderSettings settings, in GiFog fog)
    {
        var isNew = Gi.PrepareChanges(scene, settings, fog, _isStale, out var isEmpty);
        // Without light, and none in the picture or on its way there, there is nothing to change.
        var isNothing = isEmpty && !_isLit && !_isShown;
        if (isNothing)
            ShowBeams();
        if (!isNew)
            return;
        _isStale = false;
        if (isNothing)
            return;
        Copy(Gi.Beams, _beamsNext);
        Gi.PlanWindow(settings.ProbeBounces, _plan);
        _planCost = 0;
        foreach (var work in _plan)
            _planCost += work.Count * Cost(work.Stage);
        (_planNext, _planDone, _isUpdating, _isNextLit) = (0, 0, true, !isEmpty);
    }

    /// <summary>Makes the finished probes the current result, which shows in <paramref name="box"/>.</summary>
    private void Glide(VoxelGi.TileBox box)
    {
        Gi.Publish();
        Place(_place with { Before = _place.Now, Now = box });
        (_isGliding, _isShown, _glideFrames, _glide) = (true, true, 0, 0f);
        Copy(_beamsNow, _beamsBefore);
    }

    /// <summary>Gets ready to move: what leaves the window fades out of the picture, and the rays forget what is there.</summary>
    private void Leave((int X, int Y, int Z) next)
    {
        (_next, _isLeaving, _forgotten, _toForget) = (next, true, 0, Gi.Entries);
        var kept = VoxelGi.TileBox.Window(_window.First).And(VoxelGi.TileBox.Window(next));
        Place(_place with { Kept = kept });
        if (_isShown)
            Glide(kept);
    }

    private double Cost(VoxelGi.Stage stage) => stage switch
    {
        VoxelGi.Stage.Light => LightCost,
        VoxelGi.Stage.Gather => RayCost * Gi.Rays,
        VoxelGi.Stage.Beams => RealtimeProbes.BrickCost,
        VoxelGi.Stage.Fog => RealtimeProbes.FogCost,
        VoxelGi.Stage.Meet => MeetCost * Gi.Rays,
        _ => ProbeCost,
    };

    private void AddRays(double budget, int most)
    {
        for (var place = 0; place < BoxWindow.Tiles && budget > 0 && _works.Count < most; place++)
        {
            if (_rays[place] == Rays.Known)
                continue;
            var isMore = _rays[place] == Rays.More;
            _rays[place] = Rays.Known;
            var work = Gi.TraceTile(place, isMore);
            if (work.Count == 0)
                continue;
            _works.Add(work);
            budget -= DispatchCost + work.Count * Gi.Rays * TraceCost * (isMore ? MoreShare : 1.0);
        }
    }

    /// <summary>Takes the next works of the plan for <paramref name="budget"/>.</summary>
    private void AddUpdate(double budget)
    {
        // The last work may run over; rounding never leaves a rest for one more frame. A few places stay free for the rest of the frame.
        budget *= 1.0001;
        while (_planNext < _plan.Count && _works.Count < VoxelGi.MaxWorks - 4 && budget > 0)
        {
            var work = _plan[_planNext];
            var cost = Cost(work.Stage);
            var count = Math.Min((int)Math.Min(Math.Ceiling(budget / cost / 64) * 64, 1 << 20), work.Count - _planDone);
            _works.Add(work with { First = work.First + _planDone, Count = count });
            budget -= count * cost;
            _planDone += count;
            if (_planDone < work.Count)
                continue;
            _planNext++;
            _planDone = 0;
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _gi?.Dispose();
    }
}
