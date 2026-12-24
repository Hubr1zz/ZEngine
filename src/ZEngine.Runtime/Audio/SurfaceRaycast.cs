using System.Numerics;
using ZEngine.Audio;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>Answers the audio layer's rays from the simulation's collision geometry.</summary>
public sealed class SurfaceRaycast(ISurfaceQuery surface) : IAudioRaycast
{
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out float distance)
    {
        var hit = surface.Raycast(origin, direction * maxDistance, out var found);
        distance = found.Fraction * maxDistance;
        return hit;
    }
}
