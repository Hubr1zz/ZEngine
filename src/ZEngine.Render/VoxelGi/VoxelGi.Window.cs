using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>The part of <see cref="VoxelGi"/> for a streamed world: grids that wrap around, voxels that come in tiles, and light as a difference from the bake.</summary>
public sealed unsafe partial class VoxelGi
{
    /// <summary>Probes of a <see cref="GiWindow"/>, in every one of its lists.</summary>
    public const int WindowProbes = BoxWindow.Tiles * GiWindow.ProbesPerTile;

    /// <summary>Place of a probe list without a probe (NO_PROBE).</summary>
    public const uint NoProbe = uint.MaxValue;

    /// <summary>Moving things that count at the same time, the nearest ones to the middle of the window (GiUniforms.objects).</summary>
    public const int MaxObjects = 8;

    /// <summary>Tops in the buffers: those of the window, then one per object.</summary>
    private const int Tops = BoxWindow.Tiles + MaxObjects;

    /// <summary>BAKED_ROUND of voxel_light_window.wgsl.</summary>
    private const uint BakedRound = 4;

    /// <summary>Changed lights and moving things fade out this near to the edge of the window (m), and count for nothing outside: what stands around them there is not known.</summary>
    private const float LightFade = 4f;

    private const int TracedWords = 3;

    /// <summary>Room for traced probes at first; most of a graded grid is interpolated.</summary>
    private const int FirstEntries = 1 << 13;

    /// <summary>Voxel records and surfels of a tile in their buffers.</summary>
    private readonly record struct TopRange(uint Voxel, uint Voxels, uint Surfel, uint Surfels);

    private readonly GiWindow? _window;
    private readonly RangeAllocator _voxelSpace = new(0);
    private readonly RangeAllocator _surfelSpace = new(0);
    private readonly TopRange[] _ranges = new TopRange[Tops];
    private readonly List<(int First, int Count, uint Mode)> _litRanges = [];

    /// <summary>Whose voxels are in the last tops.</summary>
    private readonly GiObject?[] _objects = new GiObject?[MaxObjects];
    private readonly List<(float Distance, GiObject Object)> _near = [];
    private readonly List<(float Strength, Light Light)> _constant = [];
    private VoxelTop? _objectTop;

    /// <summary>What the baked light of the surfels was computed with: the baked lights and how the grids are mixed.</summary>
    private GiUniforms _baked;
    private bool _hasBaked;

    private long _metBytes;
    private int _bakedRounds;
    private bool _isCrowded;
    private readonly TextWriter _log = TextWriter.Null;

    /// <summary>Entries of the probe list and what their rays hit, by the place of a tile.</summary>
    private readonly (uint First, uint Count)[] _entries = new (uint, uint)[BoxWindow.Tiles];
    private RangeAllocator _entrySpace = new(FirstEntries);
    private bool _isFull;

    /// <param name="target">Writable textures of the picture's window (<see cref="ProbeResources"/>).</param>
    public VoxelGi(GpuDevice gpu, GiWindow window, ProbeResources target, TextWriter log)
    {
        _gpu = gpu;
        _window = window;
        _target = target;
        _log = log;
        // The list of the interpolated probes follows that of the traced ones as if all were traced.
        _count = _probes = _interpolated = WindowProbes;
        Rays = (int)Math.Min(window.Rays, VoxelScene.MaxBufferBytes / 4 / WindowProbes);
        if (Rays < window.Rays)
            log.WriteLine($"gi: {window.Rays} rays per probe do not fit {VoxelScene.MaxBufferBytes >> 20} MiB; using {Rays}");
        const ulong storage = WGPU.WGPUBufferUsage_Storage;
        const ulong grid = WindowProbes * 16;
        const ulong occupancy = Tops * (VoxelScene.TopBricks * VoxelScene.BrickWords + VoxelScene.TopBlocks * VoxelScene.MaskWords + VoxelScene.MaskWords) * 4UL;
        _uniforms = gpu.CreateBuffer("gi.uniforms", (ulong)sizeof(GiUniforms), WGPU.WGPUBufferUsage_Uniform);
        _jobs = gpu.CreateBuffer("gi.jobs", JobStride * MaxWorks, WGPU.WGPUBufferUsage_Uniform);
        _occupancy = gpu.CreateBuffer("gi.occupancy", occupancy, storage);
        _voxelSpace.Grow(1 << 18);
        _surfelSpace.Grow(1 << 19);
        CreateSurfaces();
        _probeInfo = gpu.CreateBuffer("gi.probe_info", WindowProbes * 4, storage);
        CreateEntries();
        _farTriangles = gpu.CreateBuffer("gi.far_triangles", (ulong)sizeof(FarTriangle), storage);
        _raw = gpu.CreateBuffer("gi.probes_raw", grid * (States + 1), storage | WGPU.WGPUBufferUsage_CopySrc);
        _smooth = gpu.CreateBuffer("gi.probes", grid * (States + 1), storage | WGPU.WGPUBufferUsage_CopySrc);
        _temp = gpu.CreateBuffer("gi.probes_temp", grid * (States + 1), storage);
        for (var i = 0; i < 2; i++)
            _results[i] = (nint)gpu.CreateBuffer("gi.result", grid * ResultGrids, storage | WGPU.WGPUBufferUsage_CopySrc);
        _lit = new GiUniforms
        {
            VoxelSize = window.VoxelSize,
            Tops = new UInt3(BoxWindow.Side, BoxWindow.Levels, BoxWindow.Side),
            BlockOffset = Tops * VoxelScene.TopBricks * VoxelScene.BrickWords,
            TopOffset = Tops * (VoxelScene.TopBricks * VoxelScene.BrickWords + VoxelScene.TopBlocks * VoxelScene.MaskWords),
            ProbeSpacing = window.Spacing,
            ProbeDims = new UInt3(BoxWindow.Side * GiWindow.TileCells, BoxWindow.Levels * GiWindow.TileCells, BoxWindow.Side * GiWindow.TileCells),
            ProbeCount = WindowProbes,
            Rays = (uint)Rays,
            MainLight = -1,
            IsDelta = 1,
        };
        CreateAir(16, 16);
        VideoBytes += (long)(occupancy + grid * ((States + 1) * 3 + ResultGrids * 2)) + WindowProbes * (TracedWords + 2) * 4L + HitBytes + SurfaceBytes;
        CreateMet(16);
        CreatePipelines();
    }

    private long HitBytes => _entrySpace.Capacity * 4L * Rays;

    private long SurfaceBytes => _voxelSpace.Capacity * 4L + _surfelSpace.Capacity * 32L;

    /// <summary>Which part of the world the window holds; everything in world coordinates.</summary>
    /// <param name="First">First tile.</param>
    /// <param name="PictureFirst">First tile of the picture's <see cref="ProbeWindow"/>.</param>
    /// <param name="Kept">The part that the last or the next move leaves in the window.</param>
    /// <param name="Before">The box of the previous result; it fades out towards its edge.</param>
    /// <param name="Now">That of the current one.</param>
    public readonly record struct Placement((int X, int Y, int Z) First, (int X, int Y, int Z) PictureFirst, TileBox Kept, TileBox Before, TileBox Now);

    /// <summary>Tiles from <paramref name="Low"/> up to and without <paramref name="High"/>.</summary>
    public readonly record struct TileBox((int X, int Y, int Z) Low, (int X, int Y, int Z) High)
    {
        public static TileBox Window((int X, int Y, int Z) first) => new(first, (first.X + BoxWindow.Side, first.Y + BoxWindow.Levels, first.Z + BoxWindow.Side));

        public bool Contains((int X, int Y, int Z) tile) => tile.X >= Low.X && tile.Y >= Low.Y && tile.Z >= Low.Z && tile.X < High.X && tile.Y < High.Y && tile.Z < High.Z;

        /// <summary>What both have; nothing = the empty box.</summary>
        public TileBox And(TileBox other)
        {
            var both = new TileBox((Math.Max(Low.X, other.Low.X), Math.Max(Low.Y, other.Low.Y), Math.Max(Low.Z, other.Low.Z)), (Math.Min(High.X, other.High.X), Math.Min(High.Y, other.High.Y), Math.Min(High.Z, other.High.Z)));
            return both.Low.X < both.High.X && both.Low.Y < both.High.Y && both.Low.Z < both.High.Z ? both : default;
        }
    }

    public void Place(in Placement placement)
    {
        var uniforms = _lit;
        var first = placement.First;
        uniforms.VoxelOrigin = _window!.VoxelOrigin(first);
        uniforms.ProbeOrigin = new Vector3(first.X, first.Y, first.Z) * _window.TileSize;
        var (x, y, z) = _window.Texel(first);
        uniforms.ProbeShift = new UInt3((uint)x, (uint)y, (uint)z);
        uniforms.TopShift = new UInt3((uint)(x / GiWindow.TileCells), (uint)(y / GiWindow.TileCells), (uint)(z / GiWindow.TileCells));
        uniforms.ProbeFirst = Probe(first);
        var picture = placement.PictureFirst;
        uniforms.PictureLow = new Int3(picture.X * ProbeWindow.TileCells, picture.Y * ProbeWindow.TileCells, picture.Z * ProbeWindow.TileCells);
        uniforms.PictureHigh = new Int3((picture.X + BoxWindow.Side) * ProbeWindow.TileCells - 1, (picture.Y + BoxWindow.Levels) * ProbeWindow.TileCells - 1, (picture.Z + BoxWindow.Side) * ProbeWindow.TileCells - 1);
        (uniforms.KeptLow, uniforms.KeptHigh) = (_window.VoxelOrigin(placement.Kept.Low), _window.VoxelOrigin(placement.Kept.High));
        (uniforms.BeforeLow, uniforms.BeforeHigh) = Shown(placement.Before, first);
        (uniforms.NowLow, uniforms.NowHigh) = Shown(placement.Now, first);
        Take(uniforms);
    }

    private static Int3 Probe((int X, int Y, int Z) tile) => new(tile.X * GiWindow.TileCells, tile.Y * GiWindow.TileCells, tile.Z * GiWindow.TileCells);

    /// <summary>First and last probe of a box, from the corner of the window.</summary>
    private static (Vector3 Low, Vector3 High) Shown(TileBox box, (int X, int Y, int Z) first)
    {
        var low = new Vector3(box.Low.X - first.X, box.Low.Y - first.Y, box.Low.Z - first.Z) * GiWindow.TileCells;
        var high = new Vector3(box.High.X - first.X, box.High.Y - first.Y, box.High.Z - first.Z) * GiWindow.TileCells - Vector3.One;
        return (low, high);
    }

    /// <summary>Takes what differs from the bake for the next update, lights, moving things and beams; false when it is as in the last one.</summary>
    /// <param name="isStale">The probes or the surfaces are others than in the last update.</param>
    public bool PrepareChanges(Scene scene, RenderSettings settings, in GiFog fog, bool isStale, out bool isEmpty)
    {
        var uniforms = _lit;
        uniforms.SkyRadiance = settings.ProbeSkyRadiance;
        uniforms.Rows = default;
        uniforms.Lights = default;
        var brightest = 0f;
        PlaceObjects(ref uniforms);
        var hasObjects = uniforms.ObjectCount > 0;
        // The hour of the day moves them all the time; a step that nobody sees need not start an update.
        uniforms.BakedClosed = hasObjects ? MathF.Round(_target!.ClosedShare * 64f) / 64f : 0f;
        uniforms.BakedSky = hasObjects && _target!.SkyRadiance > 0f ? MathF.Pow(2f, MathF.Round(MathF.Log2(_target.SkyRadiance) * 64f) / 64f) : 0f;
        // Of the bake's sky grids only what is left at this hour is in the picture.
        var sky = settings.ProbeSkyRadiance > 0f ? fog.Sky : 1f;
        var main = ShadowSetup.FindMainLight(scene.Lights, scene.Lights.Count);
        var sun = main >= 0 ? scene.Lights[main].Name : null;
        _constant.Clear();
        if (hasObjects)
            FindConstant(uniforms.VoxelOrigin);
        foreach (var (_, light) in _constant)
            brightest = MathF.Max(brightest, ProbeBaker.Luminous(light));
        foreach (var (baked, now) in _window!.Changes)
            brightest = MathF.Max(brightest, MathF.Max(baked is { } old ? ProbeBaker.Luminous(old) : 0f, now is { } light ? ProbeBaker.Luminous(light) : 0f));
        var (count, slots) = (0, 0);
        foreach (var (baked, now) in _window.Changes)
        {
            if (count + 2 > Scene.MaxLights)
                break;
            if (now is { } light)
                Add(light, true);
            if (baked is { } old)
                Add(old, false);
        }
        foreach (var (_, light) in _constant)
        {
            if (count == Scene.MaxLights)
                break;
            var reduced = Reduce(light, brightest, SlotOf(light)) with { State = GiLight.Baked | GiLight.Now };
            // The closed grids are those without the sun.
            if (IsSky(light))
                reduced.Luminous *= sky;
            else if (light.Type == LightType.Directional && _target!.HasTwoStates)
                reduced.Luminous *= 1f - uniforms.BakedClosed;
            uniforms.Lights[count++] = reduced;
        }
        uniforms.LightCount = (uint)count;
        TakeBeams(ref uniforms, scene.Lights, fog);
        isEmpty = count == 0 && !hasObjects && uniforms.BeamCount == 0;
        if (hasObjects)
            CheckBaked(uniforms, isStale);
        else
            _hasBaked = false;
        return Take(uniforms) || isStale;

        void Add(in Light light, bool isNow)
        {
            var share = ShareAt(light.Position, uniforms.VoxelOrigin);
            // Behind a moving thing the light of the bake goes, whichever lamps it came from.
            var isMissed = hasObjects && !isNow;
            if ((share <= 0f && !isMissed) || light.IsGlow || light.Type == LightType.Directional || ProbeBaker.Luminous(light) <= 0f)
                return;
            var reduced = Reduce(light, brightest, SlotOf(light)) with { ShareOpen = isNow ? share : 0f, ShareClosed = isNow ? 0f : share, State = isNow ? GiLight.Now : GiLight.Baked };
            if (IsSky(light))
                reduced.Luminous *= sky;
            uniforms.Lights[count++] = reduced;
        }

        bool IsSky(in Light light) => light.FollowsSky && light.Name != sun;

        // Lights with the same row share a slot: only what the row gains or loses matters.
        uint SlotOf(in Light light)
        {
            if (light.BounceRow.Length == 0 || scene.PaletteOpen.FindRow(light.BounceRow) is not { } row)
                return NoRow;
            for (var i = 0; i < slots; i++)
            {
                if (uniforms.Rows[i] == (uint)row.Index)
                    return (uint)i;
            }
            if (slots == RowSlots)
                return NoRow;
            uniforms.Rows[slots] = (uint)row.Index;
            return (uint)slots++;
        }
    }

    /// <summary>Gives the things in the window a place, and their voxels to those that are new in it.</summary>
    private void PlaceObjects(ref GiUniforms uniforms)
    {
        uniforms.Objects = default;
        uniforms.ObjectCount = 0;
        var low = uniforms.VoxelOrigin;
        var high = low + new Vector3(BoxWindow.Side, BoxWindow.Levels, BoxWindow.Side) * _window!.TileSize;
        _near.Clear();
        foreach (var thing in _window.Objects)
        {
            var center = CenterOf(thing);
            if (Inside(center, low, high) > 0f && thing.Surfels.Length > 0)
                _near.Add((Vector3.Distance(center, (low + high) * 0.5f), thing));
        }
        if (_near.Count > MaxObjects)
        {
            _near.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
            _near.RemoveRange(MaxObjects, _near.Count - MaxObjects);
        }
        for (var i = 0; i < MaxObjects; i++)
        {
            if (_objects[i] is { } old && !IsNear(old))
                _objects[i] = null;
        }
        foreach (var (_, thing) in _near)
        {
            var slot = Array.IndexOf(_objects, thing);
            if (slot < 0)
                slot = Reserve(thing);
            uniforms.ObjectCount = Math.Max(uniforms.ObjectCount, (uint)slot + 1);
            uniforms.Objects[slot] = new GiObjectPlace
            {
                Position = thing.Position,
                VoxelSize = thing.VoxelSize,
                Rotation = thing.Rotation,
                Origin = thing.Origin,
                Strength = Math.Clamp(Inside(CenterOf(thing), low, high) / LightFade, 0f, 1f),
                Center = CenterOf(thing),
                Radius = thing.Radius,
            };
        }

        static Vector3 CenterOf(GiObject thing) => thing.Position + Vector3.Transform(thing.Center, thing.Rotation);
    }

    private bool IsNear(GiObject thing)
    {
        foreach (var (_, near) in _near)
        {
            if (near == thing)
                return true;
        }
        return false;
    }

    private int Reserve(GiObject thing)
    {
        var slot = Array.IndexOf(_objects, null);
        _objects[slot] = thing;
        _objectTop ??= new VoxelTop();
        _objectTop.Clear();
        thing.Surfels.CopyTo(_objectTop.Add(thing.Surfels.Length));
        _objectTop.Join(BoxWindow.Tiles + slot);
        WriteTop(BoxWindow.Tiles + slot, _objectTop);
        return slot;
    }

    /// <summary>How much a light counts by its place in the window.</summary>
    private float ShareAt(Vector3 position, Vector3 low) => Math.Clamp(Inside(position, low, low + new Vector3(BoxWindow.Side, BoxWindow.Levels, BoxWindow.Side) * _window!.TileSize) / LightFade, 0f, 1f);

    /// <summary>
    /// How much of the beam of a lamp the window takes: as <see cref="ShareAt"/>, of the point that lies deepest in the window
    /// among those it shines at (<see cref="Reach"/>), so a lamp that stands outside and shines in counts. What stands
    /// between it and the window is not known and casts no shadow in the beam.
    /// </summary>
    private float BeamShare(in Light light, Vector3 low)
    {
        var high = low + new Vector3(BoxWindow.Side, BoxWindow.Levels, BoxWindow.Side) * _window!.TileSize;
        var (first, last) = Reach(light with { Range = light.VolRange > 0f ? light.VolRange : light.Range });
        // Only the air where the world has something to light counts (TakeBeams).
        if (_window.Content is { } content && (Vector3.Min(last, content.Max) - Vector3.Max(first, content.Min)) is var overlap && MathF.Min(overlap.X, MathF.Min(overlap.Y, overlap.Z)) <= 0f)
            return 0f;
        return Math.Clamp(Inside(Vector3.Clamp((low + high) * 0.5f, first, last), low, high) / LightFade, 0f, 1f);
    }

    /// <summary>Distance to the nearest side of a box, less than 0 outside.</summary>
    private static float Inside(Vector3 point, Vector3 low, Vector3 high)
    {
        var inside = Vector3.Min(point - low, high - point);
        return MathF.Min(inside.X, MathF.Min(inside.Y, inside.Z));
    }

    /// <summary>The unchanged lights that reach into the window; when there are too many, those that give its middle the most.</summary>
    private void FindConstant(Vector3 low)
    {
        var high = low + new Vector3(BoxWindow.Side, BoxWindow.Levels, BoxWindow.Side) * _window!.TileSize;
        var middle = (low + high) * 0.5f;
        foreach (var light in _window.Lights)
        {
            var luminous = ProbeBaker.Luminous(light);
            if (light.IsGlow || luminous <= 0f)
                continue;
            if (light.Type == LightType.Directional)
            {
                _constant.Add((float.MaxValue, light));
                continue;
            }
            if (light.Range <= 0f || Vector3.Distance(light.Position, Vector3.Clamp(light.Position, low, high)) < light.Range)
                _constant.Add((luminous / MathF.Max(Vector3.DistanceSquared(light.Position, middle), 1f), light));
        }
        var isCrowded = _constant.Count + _window.Changes.Count * 2 > Scene.MaxLights;
        if (isCrowded)
            _constant.Sort(static (a, b) => b.Strength.CompareTo(a.Strength));
        if (isCrowded && !_isCrowded)
            _log.WriteLine($"gi: {_constant.Count} lights around the camera, moving things only shade the strongest {Scene.MaxLights}");
        _isCrowded = isCrowded;
    }

    /// <summary>Keeps the baked light of the surfels only while it would come out the same.</summary>
    private void CheckBaked(in GiUniforms uniforms, bool isStale)
    {
        var baked = new GiUniforms { BakedClosed = uniforms.BakedClosed, BakedSky = uniforms.BakedSky };
        for (var i = 0; i < uniforms.LightCount; i++)
        {
            if ((uniforms.Lights[i].State & GiLight.Baked) != 0)
                baked.Lights[(int)baked.LightCount++] = uniforms.Lights[i] with { ShareClosed = 0f, State = GiLight.Baked };
        }
        _hasBaked &= !isStale && MemoryMarshal.AsBytes(new ReadOnlySpan<GiUniforms>(in baked)).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<GiUniforms>(in _baked)));
        _baked = baked;
    }

    /// <summary>The voxels of a tile, in place of those that were there.</summary>
    /// <param name="place"><see cref="BoxWindow.Place"/>; the same as in <see cref="VoxelTop.Join"/>.</param>
    /// <returns>Bytes sent to the GPU.</returns>
    public int WriteTop(int place, VoxelTop top)
    {
        var old = _ranges[place];
        _voxelSpace.Free(old.Voxel, old.Voxels);
        _surfelSpace.Free(old.Surfel, old.Surfels);
        _ranges[place] = default;
        if (!TryReserve((uint)top.VoxelCount, (uint)top.SurfelCount, out var range))
        {
            if (!_isFull)
                _log.WriteLine($"gi: the surfaces around the camera do not fit {VoxelScene.MaxBufferBytes >> 20} MiB; light goes through those left out");
            _isFull = true;
            top.Clear();
            top.Join(place);
        }
        _ranges[place] = range;
        var voxels = top.Voxels;
        for (var i = 0; i < voxels.Length; i++)
            voxels[i] += range.Surfel << VoxelScene.CountBits;
        for (var i = 2; i < top.Bricks.Length; i += VoxelScene.BrickWords)
            top.Bricks[i] += range.Voxel;
        _gpu.Write<uint>(_voxelRecords, range.Voxel * 4UL, voxels);
        _gpu.Write(_surfels, range.Surfel * 16UL, top.Surfels);
        _gpu.Write<uint>(_occupancy, (ulong)(place * top.Bricks.Length) * 4, top.Bricks);
        _gpu.Write<uint>(_occupancy, (_lit.BlockOffset + (ulong)(place * top.Blocks.Length)) * 4, top.Blocks);
        _gpu.Write<uint>(_occupancy, (_lit.TopOffset + (ulong)(place * top.Top.Length)) * 4, top.Top);
        return voxels.Length * 4 + top.SurfelCount * 16 + (top.Bricks.Length + top.Blocks.Length + top.Top.Length) * 4;
    }

    private bool TryReserve(uint voxels, uint surfels, out TopRange range)
    {
        range = default;
        const uint most = (uint)(VoxelScene.MaxBufferBytes / 16);
        while (true)
        {
            if (_voxelSpace.TryAllocate(voxels, out var voxel))
            {
                if (_surfelSpace.TryAllocate(surfels, out var surfel))
                {
                    range = new TopRange(voxel, voxels, surfel, surfels);
                    return true;
                }
                _voxelSpace.Free(voxel, voxels);
            }
            if (_surfelSpace.Capacity >= most)
                return false;
            Grow();
        }
    }

    private void Grow()
    {
        var (voxels, surfels) = ((nint)_voxelRecords, (nint)_surfels);
        var (voxelBytes, surfelBytes) = (_voxelSpace.Capacity * 4UL, _surfelSpace.Capacity * 16UL);
        VideoBytes -= SurfaceBytes;
        _voxelSpace.Grow(_voxelSpace.Capacity * 2);
        _surfelSpace.Grow(_surfelSpace.Capacity * 2);
        VideoBytes += SurfaceBytes;
        // Made anew by the next update.
        WGPU.BufferRelease(_surfelLight);
        CreateSurfaces();
        var encoder = WGPU.DeviceCreateCommandEncoder(_gpu.Device, null);
        WGPU.CommandEncoderCopyBufferToBuffer(encoder, (WGPUBufferImpl*)voxels, 0, _voxelRecords, 0, voxelBytes);
        WGPU.CommandEncoderCopyBufferToBuffer(encoder, (WGPUBufferImpl*)surfels, 0, _surfels, 0, surfelBytes);
        Finish(encoder);
        WGPU.BufferRelease((WGPUBufferImpl*)voxels);
        WGPU.BufferRelease((WGPUBufferImpl*)surfels);
        ReleaseGroups();
        CreateGroups();
        _log.WriteLine($"gi: room for {_surfelSpace.Capacity} surfels, {VideoBytes >> 20} MiB");
    }

    private void CreateSurfaces()
    {
        const ulong usage = WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopySrc;
        _voxelRecords = _gpu.CreateBuffer("gi.voxels", _voxelSpace.Capacity * 4UL, usage);
        _surfels = _gpu.CreateBuffer("gi.surfels", _surfelSpace.Capacity * 16UL, usage);
        _surfelLight = _gpu.CreateBuffer("gi.surfel_light", _surfelSpace.Capacity * 16UL, WGPU.WGPUBufferUsage_Storage);
        _hasBaked = false;
    }

    private void CreateDeltaGroups(ProbeResources target)
    {
        for (var i = 0; i < 2; i++)
        {
            _groups[8 + i] = (nint)GpuHelpers.CreateBindGroup(_gpu, "gi", (WGPUBindGroupLayoutImpl*)_layouts[(int)Stage.Delta],
            [
                GpuHelpers.BufferEntry(0, _uniforms, (ulong)sizeof(GiUniforms)),
                GpuHelpers.BufferEntry(1, _jobs, 16),
                GpuHelpers.BufferEntry(8, (WGPUBufferImpl*)_results[1 - i], WGPU.WGPU_WHOLE_SIZE),
                GpuHelpers.BufferEntry(12, (WGPUBufferImpl*)_results[i], WGPU.WGPU_WHOLE_SIZE),
                GpuHelpers.TextureEntry(14, target.Sh.View),
                GpuHelpers.TextureEntry(15, target.Aux.View),
                GpuHelpers.TextureEntry(16, target.BakedSh!.View),
                GpuHelpers.TextureEntry(17, target.BakedAux!.View),
            ]);
        }
    }

    /// <summary>Validity and walls of all probes by their place, as in the shaders' probe_info.</summary>
    public void WriteProbeInfo(ReadOnlySpan<uint> info) => _gpu.Write(_probeInfo, 0, info);

    /// <summary>The probes of a tile, whose rays have to be traced then.</summary>
    /// <param name="traced">Three words each (<see cref="PackProbe"/>).</param>
    /// <param name="interpolated">One word each, <see cref="NoProbe"/> in the places that stay empty; <see cref="GiWindow.ProbesPerTile"/> words.</param>
    public void WriteProbeList(int place, ReadOnlySpan<uint> traced, ReadOnlySpan<uint> interpolated)
    {
        var old = _entries[place];
        _entrySpace.Free(old.First, old.Count);
        _entries[place] = default;
        ClearEntries(old.First, old.Count);
        var count = (uint)(traced.Length / TracedWords);
        uint first;
        while (!_entrySpace.TryAllocate(count, out first))
        {
            // With room for all probes only the gaps between the tiles can be too small.
            Repack(Math.Min(_entrySpace.Capacity * 2, WindowProbes));
        }
        _entries[place] = (first, count);
        _gpu.Write(_probeList, first * TracedWords * 4UL, traced);
        _gpu.Write(_probeList, ((ulong)WindowProbes * TracedWords + (ulong)place * GiWindow.ProbesPerTile) * 4, interpolated);
    }

    private void ClearEntries(uint first, uint count)
    {
        Span<uint> none = stackalloc uint[GiWindow.ProbesPerTile * TracedWords];
        none.Fill(NoProbe);
        _gpu.Write<uint>(_probeList, first * TracedWords * 4UL, none[..(int)(count * TracedWords)]);
    }

    private void CreateEntries()
    {
        const ulong usage = WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopySrc;
        var none = new uint[WindowProbes * (TracedWords + 1)];
        Array.Fill(none, NoProbe);
        _probeList = _gpu.CreateBuffer<uint>("gi.probe_list", none, usage);
        _hits = _gpu.CreateBuffer("gi.hits", (ulong)HitBytes, usage);
    }

    /// <summary>Room for what the rays meet, once there is something to meet.</summary>
    private void ReserveMet()
    {
        if (_metBytes >= HitBytes)
            return;
        WGPU.BufferRelease(_met);
        CreateMet(HitBytes);
        ReleaseGroups();
        CreateGroups();
        _log.WriteLine($"gi: room for things that move, {VideoBytes >> 20} MiB");
    }

    private void CreateMet(long bytes)
    {
        VideoBytes += bytes - _metBytes;
        _metBytes = bytes;
        _met = _gpu.CreateBuffer("gi.met", (ulong)bytes, WGPU.WGPUBufferUsage_Storage);
    }

    /// <summary>Moves the entries of all tiles together, into buffers with room for <paramref name="capacity"/>.</summary>
    private void Repack(uint capacity)
    {
        var (list, hits) = ((nint)_probeList, (nint)_hits);
        VideoBytes -= HitBytes;
        _entrySpace = new RangeAllocator(capacity);
        VideoBytes += HitBytes;
        CreateEntries();
        var hitBytes = (ulong)Rays * 4;
        const ulong entryBytes = TracedWords * 4;
        var encoder = WGPU.DeviceCreateCommandEncoder(_gpu.Device, null);
        for (var place = 0; place < _entries.Length; place++)
        {
            var (first, count) = _entries[place];
            if (count == 0)
                continue;
            _entrySpace.TryAllocate(count, out var next);
            _entries[place] = (next, count);
            WGPU.CommandEncoderCopyBufferToBuffer(encoder, (WGPUBufferImpl*)list, first * entryBytes, _probeList, next * entryBytes, count * entryBytes);
            WGPU.CommandEncoderCopyBufferToBuffer(encoder, (WGPUBufferImpl*)hits, first * hitBytes, _hits, next * hitBytes, count * hitBytes);
        }
        WGPU.CommandEncoderCopyBufferToBuffer(encoder, (WGPUBufferImpl*)list, WindowProbes * entryBytes, _probeList, WindowProbes * entryBytes, WindowProbes * 4);
        Finish(encoder);
        WGPU.BufferRelease((WGPUBufferImpl*)list);
        WGPU.BufferRelease((WGPUBufferImpl*)hits);
        ReleaseGroups();
        CreateGroups();
        _log.WriteLine($"gi: room for the rays of {capacity} probes, {VideoBytes >> 20} MiB");
    }

    /// <summary>Entries of the probe list that may hold a probe.</summary>
    public int Entries
    {
        get
        {
            var end = 0u;
            foreach (var (first, count) in _entries)
                end = Math.Max(end, first + count);
            return (int)end;
        }
    }

    /// <summary>Finds what the rays of a tile's probes hit; <paramref name="isMore"/>: only of those that hit nothing in the kept part.</summary>
    public Work TraceTile(int place, bool isMore) => new(Stage.Trace, 0, (int)_entries[place].First, (int)_entries[place].Count, isMore ? 1u : 0u);

    /// <summary>Makes the rays of entries [<paramref name="first"/>, first + count) forget what they hit outside of the kept part.</summary>
    public static Work Forget(int first, int count) => new(Stage.Forget, 10, first, count, 0);

    /// <summary>The stages of an update of the window, over the surfels that are there now; allocates only while the list grows.</summary>
    public void PlanWindow(int bounces, List<Work> plan)
    {
        _litRanges.Clear();
        foreach (var range in _ranges.AsSpan(0, BoxWindow.Tiles))
        {
            if (range.Surfels > 0)
                _litRanges.Add(((int)range.Surfel, (int)range.Surfels, 0));
        }
        _litRanges.Sort(static (a, b) => a.First.CompareTo(b.First));
        var last = 0;
        for (var i = 1; i < _litRanges.Count; i++)
        {
            var (first, count, _) = _litRanges[last];
            if (first + count == _litRanges[i].First)
                _litRanges[last] = (first, count + _litRanges[i].Count, 0);
            else
                _litRanges[++last] = _litRanges[i];
        }
        if (_litRanges.Count > 0)
            _litRanges.RemoveRange(last + 1, _litRanges.Count - last - 1);
        plan.Clear();
        var rounds = Math.Max(bounces, 1);
        if (_lit.ObjectCount > 0 && (!_hasBaked || _bakedRounds != rounds))
        {
            // The bake once more, up to the light its last round read: then a thing takes away just what the bake had there.
            for (var round = 0; round < rounds; round++)
            {
                foreach (var (first, count, _) in _litRanges)
                    plan.Add(new Work(Stage.Light, 1, first, count, BakedRound + (uint)Math.Min(round, 1)));
                if (round + 1 < rounds)
                    PlanGather(Entries, 1, plan);
            }
            (_hasBaked, _bakedRounds) = (true, rounds);
        }
        if (_lit.ObjectCount > 0)
        {
            ReserveMet();
            if (Entries > 0)
                plan.Add(new Work(Stage.Meet, 11, 0, Entries, 0));
        }
        PlanBeams(Entries, plan);
        for (var i = 0; i < _lit.ObjectCount; i++)
        {
            var range = _ranges[BoxWindow.Tiles + i];
            if (_objects[i] != null && range.Surfels > 0)
                _litRanges.Add(((int)range.Surfel, (int)range.Surfels, (uint)(i + 1) << 3));
        }
        Plan(bounces, _litRanges, Entries, plan);
    }
}
