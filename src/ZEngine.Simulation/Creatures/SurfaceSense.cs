using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Simulation;

/// <summary>
/// What a creature feels of the terrain: per chunk, whether there is surface under it along -up and how high above it
/// the chunk rides (scratch, recomputed every tick); the smoothed body up vector the whole body aligns to, and the
/// support counter that switches gravity off once footing is regained (both gameplay state).
/// </summary>
[State]
public sealed partial class SurfaceSense
{
    public const int SupportCap = 100;
    private const float ProbeLift = 0.3f;

    internal SurfaceSense(int chunkCount)
    {
        Grounded = new bool[chunkCount];
        Heights = new float[chunkCount];
    }

    /// <summary>Smoothed surface normal the body aligns to.</summary>
    [StateField("up")]
    public Vector3 Up { get; internal set; } = Vector3.UnitY;

    /// <summary>Consecutive ticks with support (capped); gravity is off once it reaches the plan's regain threshold.</summary>
    [StateField("support")]
    public int Support { get; internal set; }

    /// <summary>Per chunk: surface found under it in the last tick.</summary>
    [NotState("scratch: Update fills it in every tick before it is read")]
    internal bool[] Grounded { get; }

    /// <summary>Per chunk: height above the surface along up in the last tick.</summary>
    [NotState("scratch: Update fills it in every tick before it is read")]
    internal float[] Heights { get; }

    public bool IsSupported(CreaturePlan plan) => Support >= Math.Max(1, plan.RegainTicks);

    /// <summary>
    /// Probes under every chunk and around it (slightly inflated spheres), counts support (a planted foot with ground
    /// under the body, or any contact; limbless plans need only ground), and moves <see cref="Up"/> toward the average
    /// surface normal around the body.
    /// </summary>
    internal void Update(CreaturePlan plan, ChunkBody body, LimbSet limbs, ISurfaceQuery surface, float dt)
    {
        var upTarget = Vector3.Zero;
        var touching = false;
        var anyGround = false;
        for (var i = 0; i < body.Count; i++)
        {
            var position = body.Chunks[i].Position;
            var def = plan.Chunks[i];
            Grounded[i] = surface.Raycast(position + Up * ProbeLift, -Up * (ProbeLift + def.RideHeight * 3f), out var hit);
            if (Grounded[i])
            {
                Heights[i] = Vector3.Dot(position - hit.Point, Up);
                upTarget += hit.Normal * 0.5f;
                anyGround = true;
            }
            if (!surface.SphereContact(position, def.Radius * 1.25f, out var contact, out _))
                continue;
            upTarget += contact;
            touching = true;
        }
        foreach (var limb in limbs.Limbs)
        {
            if (limb.Planted)
                upTarget += limb.GripNormal;
        }

        var footing = limbs.Count == 0 || limbs.PlantedCount > 0;
        if ((footing && anyGround) || touching)
            Support = Math.Min(Support + 1, SupportCap);
        else
            Support = 0;

        var follow = 1f - MathF.Exp(-plan.SurfaceFollow * dt);
        if (!IsSupported(plan) || upTarget.LengthSquared() < 1e-8f)
            upTarget = Vector3.UnitY;
        else
            upTarget = Vector3.Normalize(upTarget);
        Up = Creature.SafeNormalize(Up + (upTarget - Up) * follow, Up);
    }

    internal static SurfaceSense Read(ParamReader reader, string prefix, int chunkCount)
    {
        var sense = new SurfaceSense(chunkCount);
        sense.LoadState(reader, prefix);
        return sense;
    }

    partial void OnStateRead(ParamReader reader, string prefix)
    {
        if (Support is < 0 or > SupportCap)
            throw new FormatException($"state: {reader.Prefix}{prefix}support must be 0..{SupportCap}");
        if (MathF.Abs(Up.Length() - 1f) > 1e-3f)
            throw new FormatException($"state: {reader.Prefix}{prefix}up must be a unit vector");
    }
}
