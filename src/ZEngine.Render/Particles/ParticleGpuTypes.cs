using System.Numerics;
using System.Runtime.InteropServices;

namespace ZEngine.Render;

/// <summary>WGSL <c>Particle</c> (particle_struct.wgsl, 64 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuParticle
{
    public Vector3 Position;
    public float Age;
    public Vector3 Velocity;
    public float Life;
    public Vector3 Color;
    public float Size;
    public uint Emitter;
    public uint Generation;
    public float Brightness;
    public uint Flags;
}

/// <summary>
/// WGSL <c>Emitter</c> (particle_common.wgsl, 80 bytes). The table is uploaded once per simulation step (dynamic
/// offset) because <see cref="Cycles"/> and <see cref="Wraps"/> carry that step's <see cref="SpawnClock"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuParticleEmitter
{
    /// <summary>Row value meaning "the fog rows per light component" (ParticleType.AtmosphereRow).</summary>
    public const uint AtmosphereRow = 0xFFFFFFFEu;

    public Vector3 ShapeA;
    public uint Shape;
    public Vector3 ShapeB;
    public uint First;
    public float Rate;
    public uint Capacity;
    public uint Seed;
    public uint Row;
    public float Brightness;
    public uint Enabled;
    /// <summary>Spawn cycles per clock wrap (<see cref="ParticleClock.Period"/>).</summary>
    public float Period;
    /// <summary>Generations per clock wrap (<see cref="ParticleClock.Generations"/>).</summary>
    public uint Generations;
    /// <summary>This step's <see cref="SpawnClock.Cycles"/>.</summary>
    public float Cycles;
    /// <summary>This step's <see cref="SpawnClock.Wraps"/>.</summary>
    public uint Wraps;
    /// <summary>Share 0..1 of the scheduled spawns that happen (<see cref="ParticlePass.SetThrottle"/>; 1 = all).</summary>
    public float Throttle;
    /// <summary>Height at which the particles end (<see cref="ParticleEmitter.Floor"/>).</summary>
    public float Floor;
}

/// <summary>WGSL <c>ParticleStep</c> (particle_common.wgsl, 32 bytes in a 256-byte dynamic-offset slot).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuParticleStep
{
    public uint Frame;
    public float Time;
    public float Dt;
    public uint Shade;
    public uint WindCount;
    public uint ColliderCount;
    public uint Pad0;
    public uint Pad1;
}

/// <summary>WGSL <c>WindVolume</c> (particle_common.wgsl, 48 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuWindVolume
{
    public Vector3 Center;
    public uint Shape;
    public Vector3 Extent;
    public float Falloff;
    public Vector3 Velocity;
    public float Turbulence;
}

/// <summary>WGSL <c>Collider</c> (particle_common.wgsl, 32 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuParticleCollider
{
    public Vector3 A;
    public uint Kind;
    public Vector3 B;
    public uint Pad0;
}
