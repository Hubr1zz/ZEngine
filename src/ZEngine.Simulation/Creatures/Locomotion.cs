using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>
/// Turns the intent into a desired velocity per chunk. Chunk 0 leads: it heads along the intent (projected onto the
/// surface, so pushing into a wall becomes climbing it), weaving side to side when the plan undulates; with no surface
/// under it, it has gone over a convex edge and curls down around it. Every other chunk heads for the chunk in front of
/// it at the same speed (follow the leader), so the body traces the leader's path around turns and over edges instead
/// of every chunk sliding toward the goal. Propulsion scales with the share of feet planted. The weave phase is
/// gameplay state (it advances with the distance the leader covers).
/// </summary>
[State]
public sealed partial class Locomotion
{
    /// <summary>Weave phase in radians, [0, 2π).</summary>
    [StateField("phase")]
    public float Phase { get; internal set; }

    internal void Desired(CreaturePlan plan, ChunkBody body, SurfaceSense sense, LimbSet limbs, Vector3 intent, Span<Vector3> desired)
    {
        var up = sense.Up;
        var move = Creature.MoveDirection(intent, up);
        var grip = 1f;
        if (limbs.Count > 0)
            grip = plan.MinGrip + (1f - plan.MinGrip) * limbs.PlantedCount / limbs.Count;
        var lead = move * (plan.Speed * grip);
        var speed = lead.Length();
        if (speed < 1e-6f)
        {
            desired.Clear();
            return;
        }
        var direction = lead / speed;
        desired[0] = lead;
        if (plan.UndulationAmplitude > 0f)
        {
            // Heading offset A·cos(phase): the sideways drift is its integral, A·sin, centered on the line to the goal
            // (A·sin(phase) here would drift to one side only, 1 − cos ≥ 0).
            direction = Vector3.Transform(direction, Quaternion.CreateFromAxisAngle(up, plan.UndulationAmplitude * MathF.Cos(Phase)));
            desired[0] = direction * speed;
        }
        if (!sense.Grounded[0])
            desired[0] = Creature.SafeNormalize(direction - up, direction) * speed;
        for (var i = 1; i < body.Count; i++)
        {
            var toLeader = Creature.MoveDirection(Creature.SafeNormalize(body.Chunks[i - 1].Position - body.Chunks[i].Position, direction), up);
            desired[i] = toLeader.LengthSquared() < 1e-8f ? lead : toLeader * speed;
        }
    }

    /// <summary>Advances the weave by the distance the leader moved along the surface this tick.</summary>
    internal void Advance(CreaturePlan plan, ChunkBody body, Vector3 up, float dt)
    {
        if (plan.UndulationAmplitude <= 0f)
            return;
        var velocity = body.Chunks[0].Velocity;
        var tangential = (velocity - up * Vector3.Dot(velocity, up)).Length();
        var phase = Phase + 2f * MathF.PI * tangential * dt / plan.UndulationWavelength;
        Phase = phase - 2f * MathF.PI * MathF.Floor(phase / (2f * MathF.PI));
        // Float rounding can land just outside [0, 2π) after the wrap; Read only accepts that range.
        if (Phase < 0f)
            Phase += 2f * MathF.PI;
        if (Phase >= 2f * MathF.PI)
            Phase = 0f;
    }

    partial void OnStateRead(ParamReader reader, string prefix)
    {
        if (Phase is < 0f or >= 2f * MathF.PI)
            throw new FormatException($"state: {reader.Prefix}{prefix}phase must be in [0, 2π)");
    }
}
