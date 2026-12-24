using System.Text;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Streaming;

/// <summary>
/// Hash of what a scene tells the simulation, for the head of a replay (<see cref="ReplayScene"/>): moving a lamp leaves it
/// alone, moving a wall does not. Model files count only where their triangles are solid.
/// </summary>
public static class SceneFingerprint
{
    /// <param name="simulation">Ids of the components the simulation and the game read.</param>
    /// <param name="world">The world the scene was composed from, or null for a single scene file.</param>
    public static ulong Compute(ComposedScene scene, IReadOnlyCollection<string> simulation, string assetRoot, WorldFile? world = null)
    {
        var text = new StringBuilder(scene.ContentText(simulation));
        var models = new ModelHashes(assetRoot);
        foreach (var (entity, collider) in scene.Each<ColliderComponent>())
        {
            if (collider.Shape == ColliderShape.Model && entity.Has<ModelComponent>())
                text.Append(entity.Id).Append(" model ").Append(Convert.ToHexString(models.Of(entity.Get<ModelComponent>().Source))).Append('\n');
        }
        if (world == null)
            return Fnv1a64.Hash(text.ToString());
        text.Append(FormattableString.Invariant($"{world.Stream}\n"));
        foreach (var (entity, region) in scene.Each<RegionComponent>())
        {
            if (region.FarOnly)
                text.Append(entity.Id).Append(" far_only\n");
        }
        return Fnv1a64.Hash(text.ToString());
    }
}
