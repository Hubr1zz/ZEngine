using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>Orthonormal body frame: forward (back chunk to chunk 0, in the surface plane), up (smoothed surface normal), left.</summary>
public readonly record struct BodyFrame(Vector3 Forward, Vector3 Up, Vector3 Left);

/// <summary>
/// A creature (chunk bodies after Rain World, in 3D), assembled from parts that its <see cref="CreaturePlan"/> sizes: a
/// <see cref="ChunkBody"/> (chunks and constraints), a <see cref="SurfaceSense"/> (ground probes, body up, support), a
/// <see cref="LimbSet"/> (feet gripping terrain) and a <see cref="Locomotion"/> (desired velocity per chunk). Where it
/// wants to go comes from outside each tick (the field's <see cref="ICreatureDriver"/>) and is kept as <see cref="Wish"/>.
/// Surface following replaces gravity while the body is supported, so the same rules walk on ground, walls and over edges. Everything here is gameplay state: deterministic, fixed step, in the
/// state export. A creature touches nothing but itself and the read-only terrain, so creatures can step in parallel.
/// Presentation (bones, tails, swing arcs) reads it, see ZEngine.Animation.
/// </summary>
[State]
public sealed class Creature
{
    private Creature(CreaturePlan plan, int planIndex, ChunkBody body, SurfaceSense sense, LimbSet limbs, Locomotion locomotion)
    {
        Plan = plan;
        PlanIndex = planIndex;
        Body = body;
        Sense = sense;
        Limbs = limbs;
        Locomotion = locomotion;
    }

    [NotState("the plan PlanIndex names in the plans of the field, which writes them")]
    public CreaturePlan Plan { get; internal set; }

    /// <summary>Index of <see cref="Plan"/> in the field's plan list.</summary>
    [StateByHand("Write: plan")]
    public int PlanIndex { get; }

    [StateByHand("Write: its own state type, sized by the plan")]
    public ChunkBody Body { get; private set; }

    [StateByHand("Write: its own state type, sized by the plan")]
    public SurfaceSense Sense { get; private set; }

    [StateByHand("Write: its own state type, sized by the plan")]
    public LimbSet Limbs { get; private set; }

    [StateByHand("Write: its own state type")]
    public Locomotion Locomotion { get; private set; }

    /// <summary>The wish applied in the last tick (world space, magnitude 0..1); the presentation reads it (where the head looks).</summary>
    [StateByHand("Write: wish")]
    public Vector3 Wish { get; private set; }

    public ReadOnlySpan<BodyChunk> Chunks => Body.Chunks;

    public Vector3 Up => Sense.Up;

    public bool Supported => Sense.IsSupported(Plan);

    public BodyFrame Frame => ComputeFrame(Body.Chunks[0].Position, Body.Chunks[Plan.FrameBack].Position, Sense.Up);

    /// <summary>The chunk limbs hang from and cameras follow: the middle one.</summary>
    public Vector3 Center => Body.Chunks[Body.Count / 2].Position;

    public Vector3 Shoulder(int limb, BodyFrame frame) => LimbSet.Shoulder(Plan, Body, limb, frame);

    public static BodyFrame ComputeFrame(Vector3 front, Vector3 back, Vector3 up)
    {
        var forward = front - back;
        forward -= up * Vector3.Dot(forward, up);
        if (forward.LengthSquared() < 1e-10f)
            forward = Vector3.Cross(Vector3.UnitX, up);
        if (forward.LengthSquared() < 1e-10f)
            forward = Vector3.Cross(Vector3.UnitZ, up);
        forward = Vector3.Normalize(forward);
        return new BodyFrame(forward, up, Vector3.Normalize(Vector3.Cross(up, forward)));
    }

    /// <summary>
    /// Places a creature on the surface below (x, z), its middle chunk there and the others strung along
    /// <paramref name="yaw"/> (radians, 0 looks down -Z, as the camera convention), feet planted under the shoulders.
    /// </summary>
    public static Creature Spawn(CreaturePlan plan, int planIndex, ISurfaceQuery surface, float x, float z, float yaw)
    {
        var creature = Stand(plan, planIndex, x, z, yaw, (columnX, columnZ) => SurfaceTop(surface, columnX, columnZ));
        creature.Limbs.Plant(plan, creature.Body, creature.Frame, surface);
        return creature;
    }

    /// <summary>
    /// Places a creature whose middle stands on <paramref name="ground"/>, all chunks at that height, without looking for a
    /// surface: in a streamed world the cells come later. The feet find their grips in the first ticks.
    /// </summary>
    public static Creature Place(CreaturePlan plan, int planIndex, Vector3 ground, float yaw)
    {
        var creature = Stand(plan, planIndex, ground.X, ground.Z, yaw, (_, _) => ground.Y);
        creature.Limbs.Hang(plan, creature.Body, creature.Frame);
        return creature;
    }

    /// <summary>
    /// Makes the body new, as <see cref="Place"/> does: when the creature gets its body back, and while it has none, so
    /// that what is left in memory is the same after a state was read as after a continuous run.
    /// </summary>
    internal void Restand(Vector3 ground, float yaw)
    {
        var fresh = Place(Plan, PlanIndex, ground, yaw);
        Body = fresh.Body;
        Sense = fresh.Sense;
        Limbs = fresh.Limbs;
        Locomotion = fresh.Locomotion;
        Wish = Vector3.Zero;
    }

    private static Creature Stand(CreaturePlan plan, int planIndex, float x, float z, float yaw, Func<float, float, float> heightAt)
    {
        var count = plan.Chunks.Length;
        var creature = new Creature(plan, planIndex, new ChunkBody(count), new SurfaceSense(count), new LimbSet(plan.LimbCount), new Locomotion());
        var forward = MathUtil.ForwardFromYawPitch(yaw, 0f);
        var middle = count / 2;
        for (var i = 0; i < count; i++)
        {
            var offset = 0f;
            for (var j = i + 1; j <= middle; j++)
                offset += plan.Chunks[j].Link;
            for (var j = middle + 1; j <= i; j++)
                offset -= plan.Chunks[j].Link;
            var column = new Vector3(x, 0f, z) + forward * offset;
            creature.Body[i].Position = new Vector3(column.X, heightAt(column.X, column.Z) + plan.Chunks[i].RideHeight, column.Z);
        }
        creature.Sense.Support = Math.Max(1, plan.RegainTicks);
        return creature;
    }

    /// <summary>Height of the first surface hit straight down from far above (x, z), or 0 when there is none.</summary>
    public static float SurfaceTop(ISurfaceQuery surface, float x, float z)
    {
        const float Top = 1000f;
        if (surface.Raycast(new Vector3(x, Top, z), new Vector3(0f, -2f * Top, 0f), out var hit))
            return hit.Point.Y;
        return 0f;
    }

    /// <summary>
    /// One tick: sense, desired velocities, forces, swept integration, constraints, terrain pushout, limbs.
    /// <paramref name="wish"/> is the direction of travel in world space with magnitude 0..1.
    /// </summary>
    internal void Step(Vector3 wish, ISurfaceQuery surface, float dt)
    {
        Wish = wish;
        Sense.Update(Plan, Body, Limbs, surface, dt);
        Span<Vector3> desired = stackalloc Vector3[Body.Count];
        Locomotion.Desired(Plan, Body, Sense, Limbs, wish, desired);
        Body.ApplyForces(Plan, Sense, desired, dt);
        Body.Integrate(Plan, surface, dt);
        Body.SolveConstraints(Plan, dt);
        Body.Pushout(Plan, surface, Sense.Up);
        Limbs.Step(Plan, Body, Frame, surface, dt);
        Locomotion.Advance(Plan, Body, Sense.Up, dt);
    }

    /// <summary>A wish projected onto the surface plane; the part pushing into the surface becomes "up the surface".</summary>
    public static Vector3 MoveDirection(Vector3 intent, Vector3 up)
    {
        var magnitude = MathF.Min(intent.Length(), 1f);
        if (magnitude < 1e-3f)
            return Vector3.Zero;
        var direction = Vector3.Normalize(intent);
        var along = Vector3.Dot(direction, up);
        var tangent = direction - up * along;
        if (along < 0f)
        {
            var climb = Vector3.UnitY - up * up.Y;
            if (climb.LengthSquared() > 1e-6f)
                tangent += Vector3.Normalize(climb) * -along;
        }
        if (tangent.LengthSquared() < 1e-8f)
            return Vector3.Zero;
        return Vector3.Normalize(tangent) * magnitude;
    }

    internal static Vector3 SafeNormalize(Vector3 value, Vector3 fallback)
    {
        var length = value.Length();
        if (!(length > 1e-6f))
            return fallback;
        return value / length;
    }

    internal void Write(ParamWriter writer, string prefix)
    {
        writer.Set(prefix + "plan", PlanIndex);
        Sense.WriteState(writer, prefix);
        Locomotion.WriteState(writer, prefix);
        TerrainDesc.WriteVector(writer, prefix + "wish", Wish);
        Body.WriteState(writer, prefix);
        Limbs.WriteState(writer, prefix);
    }

    internal static Creature Read(ParamReader reader, string prefix, IReadOnlyList<CreaturePlan> plans)
    {
        var planIndex = reader.GetInt32(prefix + "plan");
        if (planIndex < 0 || planIndex >= plans.Count)
            throw new FormatException($"state: {reader.Prefix}{prefix}plan {planIndex} is out of range");
        var plan = plans[planIndex];
        var count = plan.Chunks.Length;
        return new Creature(plan, planIndex, ChunkBody.Read(reader, prefix, count), SurfaceSense.Read(reader, prefix, count), LimbSet.Read(reader, prefix, plan.LimbCount), Locomotion.ReadState(reader, prefix)) { Wish = TerrainDesc.ReadVector(reader, prefix + "wish") };
    }
}
