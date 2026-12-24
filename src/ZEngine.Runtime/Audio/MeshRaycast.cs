using System.Numerics;
using ZEngine.Audio;
using ZEngine.Render;

namespace ZEngine.Runtime;

/// <summary>Answers the audio layer's rays from the meshes as they are drawn, for scenes without collision geometry.</summary>
internal sealed class MeshRaycast(Scene scene) : IAudioRaycast
{
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out float distance)
    {
        var hit = ScenePicker.Raycast(scene, origin, direction, out var found) && found.Distance <= maxDistance;
        distance = found.Distance;
        return hit;
    }
}
