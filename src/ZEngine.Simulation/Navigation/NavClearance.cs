using System.Numerics;
using System.Runtime.InteropServices;

namespace ZEngine.Simulation;

/// <summary>
/// How big a body fits on a navigation node (S8, docs/S8攀爬导航.md section 11): the radius of the largest ball that can
/// rest there. The ball starts as a point on the node and grows; whatever it touches pushes it aside, so in an inner
/// corner it moves out along both faces (a big body rounds the corner without filling it), while between two faces that
/// oppose each other (the jambs of a door, floor and lintel) it is stuck, and that is the node's clearance. The ball may
/// not lose the node: its center stays within twice its radius and half a voxel of it.
/// <para>
/// Obstacles are the surface faces of the voxel grid as small discs at their true place and with their true normal, so a
/// gap is measured by its real width and slopes are no staircases. Because the ball grows in steps no longer than its
/// radius, it never jumps over a thin wall. A pure function of the faces within <see cref="Reach"/> voxels of the node,
/// taken in world order: two chunks that both see a node give it the same number.
/// </para>
/// </summary>
internal sealed class NavClearance
{
    /// <summary>Steps of clearance per voxel.</summary>
    public const int PerVoxel = 8;

    /// <summary>Largest clearance, in voxels: the ball does not grow further.</summary>
    public const int MaxVoxels = 4;

    /// <summary>Faces farther than this many voxels from a node (along any axis) are not looked at.</summary>
    public const int Reach = 2 * MaxVoxels + 1;

    // Lengths below are in voxels.
    private const float DiscRadius = 0.5f;
    private const float Tolerance = 0.02f;
    private const int MaxPushes = 8;
    private const int BlockShift = 2;
    private const int ShellsPerVoxel = 2;
    private const int Shells = 16 * ShellsPerVoxel;

    private readonly record struct Disc(int X, int Y, int Z, Vector3 Position, Vector3 Normal);

    private readonly record struct Obstacle(Vector3 Offset, Vector3 Normal, float Near);

    private readonly int _blocks;
    private readonly List<Disc>?[] _discs;
    private readonly float _perMeter;
    private readonly List<Obstacle> _obstacles = [];
    // The same from near to far: shells of equal distance, and in each the order they came in.
    private readonly int[] _shellEnd = new int[Shells];
    private Obstacle[] _sorted = [];

    /// <param name="extent">Voxels along an edge of the grid; its origin must lie on a multiple of four world voxels, so blocks are the same for every chunk.</param>
    public NavClearance(int extent, float voxel)
    {
        _blocks = (extent + (1 << BlockShift) - 1) >> BlockShift;
        _discs = new List<Disc>?[_blocks * _blocks * _blocks];
        _perMeter = 1f / voxel;
    }

    /// <summary>Adds a face of the grid; faces must come in the order z, y, x, direction.</summary>
    public void Add(int x, int y, int z, Vector3 position, Vector3 normal) => (_discs[((z >> BlockShift) * _blocks + (y >> BlockShift)) * _blocks + (x >> BlockShift)] ??= []).Add(new Disc(x, y, z, position, normal));

    /// <summary>Clearance of the node on voxel (x, y, z), in steps of 1 / <see cref="PerVoxel"/> voxel.</summary>
    public int Measure(int x, int y, int z, Vector3 position, Vector3 normal)
    {
        Collect(x, y, z, position, normal);
        const int most = MaxVoxels * PerVoxel;
        if (_obstacles.Count == 0)
            return most;
        var steps = FreeSteps(normal);
        var center = normal * (steps / (float)PerVoxel);
        if (steps < most)
            Sort();
        while (steps < most)
        {
            // Never more than half the radius it already has, so nothing is jumped over.
            var step = Math.Min(most - steps, Math.Clamp(steps / 2, 1, 4));
            var grown = center;
            while (step > 0 && !Grow(ref grown, normal, steps, steps + step))
            {
                step /= 2;
                grown = center;
            }
            if (step == 0)
                break;
            center = grown;
            steps += step;
        }
        return steps;
    }

    // Counting sort of the obstacles into shells.
    private void Sort()
    {
        if (_sorted.Length < _obstacles.Count)
            _sorted = new Obstacle[_obstacles.Count * 2];
        Array.Clear(_shellEnd);
        foreach (ref readonly var obstacle in CollectionsMarshal.AsSpan(_obstacles))
            _shellEnd[ShellOf(obstacle)]++;
        var start = 0;
        for (var shell = 0; shell < Shells; shell++)
        {
            var count = _shellEnd[shell];
            _shellEnd[shell] = start;
            start += count;
        }
        // Filling a shell moves its start to its end.
        foreach (ref readonly var obstacle in CollectionsMarshal.AsSpan(_obstacles))
            _sorted[_shellEnd[ShellOf(obstacle)]++] = obstacle;
    }

    private static int ShellOf(in Obstacle obstacle) => Math.Clamp((int)(obstacle.Near * ShellsPerVoxel), 0, Shells - 1);

    // Steps the ball surely grows before anything touches it: it moves straight along the normal, and every ball is inside the
    // next, so the growth below can start here.
    private int FreeSteps(Vector3 normal)
    {
        var free = (float)MaxVoxels;
        foreach (var obstacle in _obstacles)
        {
            // The first radius at which a ball resting on the node reaches the sphere around the disc.
            var around = obstacle.Near + DiscRadius;
            var rise = 1f + 2f * Dot(obstacle.Offset, normal);
            if (rise > 0f)
                free = MathF.Min(free, (around * around - DiscRadius * DiscRadius) / rise);
        }
        return Math.Max(0, (int)(free * PerVoxel - 0.01f));
    }

    // The faces that rise above the plane of the node: a ball resting on the plane touches no others.
    private void Collect(int x, int y, int z, Vector3 position, Vector3 normal)
    {
        _obstacles.Clear();
        var last = _blocks - 1;
        const float half = ((1 << BlockShift) - 1) * 0.5f;
        var up = half * (MathF.Abs(normal.X) + MathF.Abs(normal.Y) + MathF.Abs(normal.Z)) + 2f;
        for (var bz = Math.Max(0, z - Reach) >> BlockShift; bz <= Math.Min(last, z + Reach >> BlockShift); bz++)
        {
            for (var by = Math.Max(0, y - Reach) >> BlockShift; by <= Math.Min(last, y + Reach >> BlockShift); by++)
            {
                for (var bx = Math.Max(0, x - Reach) >> BlockShift; bx <= Math.Min(last, x + Reach >> BlockShift); bx++)
                {
                    if (_discs[(bz * _blocks + by) * _blocks + bx] is not { } block)
                        continue;
                    // The whole block lies below the plane: its corner farthest up, and a voxel each for how far the two faces are off their voxels.
                    var middle = new Vector3((bx << BlockShift) + half - x, (by << BlockShift) + half - y, (bz << BlockShift) + half - z);
                    if (Dot(middle, normal) + up <= Tolerance - DiscRadius)
                        continue;
                    foreach (ref readonly var disc in CollectionsMarshal.AsSpan(block))
                    {
                        if (Math.Abs(disc.X - x) > Reach || Math.Abs(disc.Y - y) > Reach || Math.Abs(disc.Z - z) > Reach)
                            continue;
                        var offset = (disc.Position - position) * _perMeter;
                        var above = Dot(offset, normal);
                        if (above <= Tolerance - DiscRadius)
                            continue;
                        var tilt = Dot(disc.Normal, normal);
                        if (above <= Tolerance && above + DiscRadius * MathF.Sqrt(MathF.Max(0f, 1f - tilt * tilt)) <= Tolerance)
                            continue;
                        _obstacles.Add(new Obstacle(offset, disc.Normal, MathF.Sqrt(Dot(offset, offset)) - DiscRadius));
                    }
                }
            }
        }
    }

    // Grows the ball around `center` (relative to the node) from one radius to the next and lets the obstacles push it.
    private bool Grow(ref Vector3 center, Vector3 normal, int from, int to)
    {
        var radius = to / (float)PerVoxel;
        center += normal * ((to - from) / (float)PerVoxel);
        // Those a ball of this size could touch wherever it may go.
        var shell = Math.Min(Shells - 1, (int)((3f * radius + 0.5f + Tolerance) * ShellsPerVoxel));
        var obstacles = _sorted.AsSpan(0, _shellEnd[shell]);
        var before = Vector3.Zero;
        for (var push = 0; push <= MaxPushes; push++)
        {
            var away = MathF.Sqrt(Dot(center, center));
            if (away > 2f * radius + 0.5f || MathF.Max(MathF.Abs(center.X), MathF.Max(MathF.Abs(center.Y), MathF.Abs(center.Z))) + radius > Reach - 0.5f)
                return false;
            // The deepest contact: the node's own plane, or the nearest disc in front of the ball's center.
            var depth = radius - Dot(center, normal);
            var toward = normal;
            foreach (ref readonly var obstacle in obstacles)
            {
                if (obstacle.Near - away >= radius)
                    continue;
                var reach = center - obstacle.Offset;
                // Farther than the deepest contact so far by the whole disc: it cannot be deeper.
                var limit = radius - depth + DiscRadius + 0.001f;
                if (from > 0 && Dot(reach, reach) >= limit * limit)
                    continue;
                var height = Dot(reach, obstacle.Normal);
                if (height < 0f)
                {
                    // Behind the face. A lid lower than the very first ball is the one case where that means a hit.
                    if (from == 0 && Dot(obstacle.Normal, normal) < 0f && Dot(obstacle.Offset, normal) > 0f && Beside(reach, obstacle.Normal, height) <= DiscRadius)
                        return false;
                    continue;
                }
                var beside = Beside(reach, obstacle.Normal, height);
                Vector3 line;
                float distance;
                if (beside <= DiscRadius)
                {
                    distance = height;
                    line = obstacle.Normal;
                }
                else
                {
                    var rim = beside - DiscRadius;
                    distance = MathF.Sqrt(height * height + rim * rim);
                    line = (obstacle.Normal * height + (reach - obstacle.Normal * height) * (rim / beside)) / distance;
                }
                if (radius - distance <= depth)
                    continue;
                depth = radius - distance;
                toward = line;
            }
            if (depth <= Tolerance)
                return true;
            if (Dot(toward, before) < -0.95f)
                return false;
            center += toward * depth;
            before = toward;
        }
        return false;
    }

    private static float Beside(Vector3 reach, Vector3 normal, float height)
    {
        var flat = reach - normal * height;
        return MathF.Sqrt(Dot(flat, flat));
    }

    // Written out: the order of the additions, and with it the last bit, must not depend on the processor.
    private static float Dot(Vector3 a, Vector3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
}
