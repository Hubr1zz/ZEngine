using System.Numerics;
using Roslyn.Utilities;

namespace ZEngine.Render;

/// <summary>
/// CPU mirror of the motion vector math of geometry.wgsl: how a slot's flags name its previous transform, where a
/// model point was one frame ago, and the screen motion written to gbuffer.motion. Tests compare the G-buffer with
/// <see cref="Motion"/>.
/// </summary>
public static class MeshMotionMath
{
    /// <summary>Slot flags from this bit up hold the instance's index in the motion table plus one; 0 = static (<c>SLOT_DYNAMIC_SHIFT</c>).</summary>
    public const int DynamicShift = 8;

    /// <summary>Dynamic instances the flag bits can name.</summary>
    public const int MaxDynamic = (1 << (32 - DynamicShift)) - 1;

    /// <summary>gbuffer.motion of a point behind the previous camera: leaves the screen, so TAA finds no history.</summary>
    public static readonly Vector2 NoHistory = new(4f);

    /// <summary>The flag bits of dynamic instance <paramref name="index"/> (or-ed onto live and casts).</summary>
    public static uint Flags(int index) => (uint)(index + 1) << DynamicShift;

    /// <summary>Index in the motion table the flags name, or -1 for a static slot.</summary>
    public static int DynamicIndex(uint flags) => (int)(flags >> DynamicShift) - 1;

    /// <summary>
    /// True when the transform draws nothing (linear part zero: hosts hide an instance by scaling it to 0). An instance
    /// that was hidden in the previous frame has no previous position.
    /// </summary>
    public static bool Hidden(in GpuMeshMotion rows)
    {
        var x = new Vector3(rows.Row0.X, rows.Row0.Y, rows.Row0.Z);
        var y = new Vector3(rows.Row1.X, rows.Row1.Y, rows.Row1.Z);
        var z = new Vector3(rows.Row2.X, rows.Row2.Y, rows.Row2.Z);
        return x.LengthSquared() + y.LengthSquared() + z.LengthSquared() < 1e-12f;
    }

    /// <summary>Screen uv (0..1, y down) of a clip position (<c>clip_uv</c>).</summary>
    public static Vector2 ClipUv(Vector4 clip) => new(clip.X / clip.W * 0.5f + 0.5f, 0.5f - clip.Y / clip.W * 0.5f);

    /// <summary>
    /// gbuffer.motion of model point <paramref name="point"/>: uv now minus uv one frame ago, from the unjittered
    /// view-projections of both frames and the instance's transform in both (the same one for a static instance).
    /// </summary>
    public static Vector2 Motion(in GpuMeshMotion current, in GpuMeshMotion previous, in Matrix4x4 viewProj, in Matrix4x4 prevViewProj, Vector3 point)
    {
        var clipNow = Vector4.Transform(new Vector4(current.Point(point), 1f), viewProj);
        var clipPrev = Vector4.Transform(new Vector4(previous.Point(point), 1f), prevViewProj);
        if (clipPrev.W <= 1e-6f)
            return NoHistory;
        return ClipUv(clipNow) - ClipUv(clipPrev);
    }
}

/// <summary>
/// Which scene instances move, and the transform each of them was drawn with in the previous frame (no GPU objects:
/// <see cref="MeshDrawResources"/> uploads <see cref="Previous"/> and sets the slot flags). An instance becomes dynamic
/// the first time it is moved and stays so until <see cref="Reset"/>. Rules: in the frame an instance appears (first
/// move, a teleport, or hidden in the previous frame) its previous transform is the current one, so it gets no motion
/// of its own; a dynamic instance that was not moved since the previous frame has previous = current as well. The
/// per-frame work is over the instances moved in this or the previous frame only, and allocates nothing.
/// </summary>
public sealed class MeshMotionTable
{
    private const int InitialCapacity = 64;

    private int[] _indexOf = [];
    private uint[] _slots = [];
    private GpuMeshMotion[] _current = [];
    private GpuMeshMotion[] _drawn = [];
    private GpuMeshMotion[] _previous = [];
    private bool[] _fresh = [];
    private bool[] _queued = [];
    private int[] _pending = [];
    private int _pendingCount;

    /// <summary>Dynamic instances.</summary>
    public int Count { get; private set; }

    /// <summary>Entries the arrays have room for (doubles when full).</summary>
    public int Capacity => _previous.Length;

    /// <summary>Per dynamic instance the transform of the previous frame, as of the last <see cref="Advance"/> (the GPU buffer's content).</summary>
    public ReadOnlySpan<GpuMeshMotion> Previous => _previous.AsSpan(0, Count);

    /// <summary>Index of scene instance <paramref name="instance"/> in the table, or -1 while it is static.</summary>
    public int IndexOf(int instance) => _indexOf[instance];

    /// <summary>Slot of dynamic instance <paramref name="index"/>.</summary>
    public uint SlotOf(int index) => _slots[index];

    /// <summary>Forgets every dynamic instance; the scene has <paramref name="instances"/> instances now (load, editor scene swap).</summary>
    public void Reset(int instances)
    {
        _indexOf = new int[instances];
        Array.Fill(_indexOf, -1);
        Count = 0;
        _pendingCount = 0;
    }

    /// <summary>
    /// Scene instance <paramref name="instance"/> (in <paramref name="slot"/>) is at <paramref name="world"/> from the
    /// next frame on. <paramref name="teleport"/>: it did not travel there, so that frame gives it no motion. Returns
    /// true when this made the instance dynamic.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public bool Move(int instance, uint slot, in Matrix4x4 world, bool teleport)
    {
        var index = _indexOf[instance];
        var added = index < 0;
        if (added)
        {
            if (Count == MeshMotionMath.MaxDynamic)
                ThrowTooMany();
            if (Count == Capacity)
                Grow();
            index = Count++;
            _indexOf[instance] = index;
            _slots[index] = slot;
            _fresh[index] = true;
            _queued[index] = false;
        }
        _current[index] = GpuMeshMotion.From(world);
        if (teleport)
            _fresh[index] = true;
        if (_queued[index])
            return added;
        _queued[index] = true;
        _pending[_pendingCount++] = index;
        return added;
    }

    /// <summary>
    /// Once per frame, after the frame's moves: sets <see cref="Previous"/> of the instances moved in this or the
    /// previous frame and remembers what this frame draws. Returns false when nothing changed; else
    /// <paramref name="first"/> and <paramref name="count"/> give the range of <see cref="Previous"/> to upload.
    /// </summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public bool Advance(out int first, out int count)
    {
        first = 0;
        count = 0;
        if (_pendingCount == 0)
            return false;
        var low = int.MaxValue;
        var high = -1;
        var kept = 0;
        for (var k = 0; k < _pendingCount; k++)
        {
            var index = _pending[k];
            var current = _current[index];
            var previous = _drawn[index];
            var fresh = _fresh[index];
            if (fresh || MeshMotionMath.Hidden(previous))
                previous = current;
            _fresh[index] = false;
            _drawn[index] = current;
            if (fresh || previous != _previous[index])
            {
                _previous[index] = previous;
                low = Math.Min(low, index);
                high = Math.Max(high, index);
            }
            // Moved in this frame: the next frame has to bring its previous transform up to date.
            if (previous != current)
                _pending[kept++] = index;
            else
                _queued[index] = false;
        }
        _pendingCount = kept;
        if (high < 0)
            return false;
        first = low;
        count = high - low + 1;
        return true;
    }

    // Outside Move, so that the message is only built when it is thrown.
    private static void ThrowTooMany() => throw new InvalidOperationException($"mesh motion: more than {MeshMotionMath.MaxDynamic} moving instances");

    private void Grow()
    {
        var capacity = Math.Max(Capacity * 2, InitialCapacity);
        Array.Resize(ref _slots, capacity);
        Array.Resize(ref _current, capacity);
        Array.Resize(ref _drawn, capacity);
        Array.Resize(ref _previous, capacity);
        Array.Resize(ref _fresh, capacity);
        Array.Resize(ref _queued, capacity);
        Array.Resize(ref _pending, capacity);
    }
}
