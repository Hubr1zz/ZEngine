using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>One body chunk: a sphere moved by velocity integration, distance constraints and terrain pushout.</summary>
[State]
public partial struct BodyChunk
{
    [StateField("position")] public Vector3 Position;
    [StateField("velocity")] public Vector3 Velocity;
}

/// <summary>
/// The chunks of a creature and their constraint table (Rain World's body chunks in 3D): consecutive chunks are held at
/// their link length, extra constraints push (minimum distance, e.g. against folding) or pull (maximum distance). Each
/// correction is also written into velocity, so the body stays springy rather than rigid. Gameplay state.
/// </summary>
[State]
public sealed partial class ChunkBody
{
    // One chunk per chunk of the body plan, so the state needs no count.
    [StateField("chunk", Length = nameof(Count))] private BodyChunk[] _chunks;

    internal ChunkBody(int count)
    {
        _chunks = new BodyChunk[count];
    }

    public ReadOnlySpan<BodyChunk> Chunks => _chunks;

    public int Count => _chunks.Length;

    internal ref BodyChunk this[int index] => ref _chunks[index];

    /// <summary>Propulsion toward each chunk's desired velocity (tangential part only), ride springs on grounded chunks, gravity, drag.</summary>
    internal void ApplyForces(CreaturePlan plan, SurfaceSense sense, ReadOnlySpan<Vector3> desired, float dt)
    {
        var up = sense.Up;
        var supported = sense.IsSupported(plan);
        var gravity = new Vector3(0f, -plan.Gravity, 0f);
        var drag = MathF.Exp(-plan.Drag * dt);
        for (var i = 0; i < _chunks.Length; i++)
        {
            ref var chunk = ref _chunks[i];
            var def = plan.Chunks[i];
            if (!supported)
                chunk.Velocity += gravity * dt;
            else
            {
                var tangential = chunk.Velocity - up * Vector3.Dot(chunk.Velocity, up);
                chunk.Velocity += (desired[i] - tangential) * MathF.Min(1f, plan.Acceleration * def.Pull * dt);
                if (sense.Grounded[i])
                    chunk.Velocity += up * ((plan.RideStiffness * (def.RideHeight - sense.Heights[i]) - plan.RideDamping * Vector3.Dot(chunk.Velocity, up)) * dt);
                else
                    chunk.Velocity += gravity * (0.5f * dt);
            }
            chunk.Velocity *= drag;
        }
    }

    /// <summary>Moves each chunk by its velocity with a swept ray, so fast falls cannot tunnel through the mesh.</summary>
    internal void Integrate(CreaturePlan plan, ISurfaceQuery surface, float dt)
    {
        for (var i = 0; i < _chunks.Length; i++)
        {
            ref var chunk = ref _chunks[i];
            var delta = chunk.Velocity * dt;
            var length = delta.Length();
            if (length < 1e-7f)
                continue;
            var direction = delta / length;
            var radius = plan.Chunks[i].Radius;
            if (surface.Raycast(chunk.Position, direction * (length + radius), out var hit) && hit.Fraction < 1f)
            {
                chunk.Position += direction * MathF.Max(0f, hit.Fraction * (length + radius) - radius);
                chunk.Velocity -= hit.Normal * MathF.Min(0f, Vector3.Dot(chunk.Velocity, hit.Normal));
                continue;
            }
            chunk.Position += delta;
        }
    }

    /// <summary>Two passes over the links (in chunk order) and then the extra constraints (in table order).</summary>
    internal void SolveConstraints(CreaturePlan plan, float dt)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 1; i < _chunks.Length; i++)
                Constrain(plan, i - 1, i, plan.Chunks[i].Link, ConstraintKind.Normal, dt);
            foreach (var constraint in plan.Constraints)
                Constrain(plan, constraint.A, constraint.B, constraint.Length, constraint.Kind, dt);
        }
    }

    /// <summary>Pushes chunks out of the terrain (two iterations each) and removes the velocity into the surface.</summary>
    internal void Pushout(CreaturePlan plan, ISurfaceQuery surface, Vector3 up)
    {
        for (var i = 0; i < _chunks.Length; i++)
        {
            ref var chunk = ref _chunks[i];
            var radius = plan.Chunks[i].Radius;
            for (var iteration = 0; iteration < 2; iteration++)
            {
                if (!surface.Pushout(chunk.Position, radius, up, radius, out var normal, out var depth))
                    break;
                chunk.Position += normal * depth;
                chunk.Velocity -= normal * MathF.Min(0f, Vector3.Dot(chunk.Velocity, normal));
            }
        }
    }

    private void Constrain(CreaturePlan plan, int a, int b, float length, ConstraintKind kind, float dt)
    {
        ref var first = ref _chunks[a];
        ref var second = ref _chunks[b];
        var delta = second.Position - first.Position;
        var distance = delta.Length();
        if (distance < 1e-6f)
            return;
        if (kind == ConstraintKind.Push && distance >= length)
            return;
        if (kind == ConstraintKind.Pull && distance <= length)
            return;
        var fix = delta / distance * ((length - distance) * plan.Elasticity * 0.5f);
        first.Position -= fix;
        second.Position += fix;
        var velocityFix = fix * (plan.ConstraintVelocity / dt);
        first.Velocity -= velocityFix;
        second.Velocity += velocityFix;
    }

    internal static ChunkBody Read(ParamReader reader, string prefix, int count)
    {
        var body = new ChunkBody(count);
        body.LoadState(reader, prefix);
        return body;
    }
}
