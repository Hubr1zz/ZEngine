using System.Numerics;
using ZEngine.Core.Scenes;

namespace ZEngine.Render;

/// <summary>
/// A box in which post settings differ from the scene's (<see cref="PostZoneComponent"/>): full edge lengths, oriented by
/// <see cref="Rotation"/>, full weight inside and fading to 0 over <see cref="Blend"/> meters outside.
/// </summary>
public readonly record struct PostZone(string Name, Vector3 Center, Quaternion Rotation, Vector3 Size, float Blend, int Priority, float Vignette)
{
    /// <summary>1 inside the box, falling linearly to 0 at <see cref="Blend"/> meters from it (0 outside when Blend is 0).</summary>
    public float Weight(Vector3 point)
    {
        var local = Vector3.Transform(point - Center, Quaternion.Conjugate(Rotation));
        var outside = Vector3.Max(Vector3.Abs(local) - Size * 0.5f, Vector3.Zero).Length();
        if (outside <= 0f)
            return 1f;
        if (Blend <= 0f)
            return 0f;
        return Math.Clamp(1f - outside / Blend, 0f, 1f);
    }
}

/// <summary>Post values at the camera after the zones: the strongest zone and its weight are for display (null = none reaches the camera).</summary>
public readonly record struct PostBlend(float Vignette, string? Zone, float Weight);

/// <summary>
/// Post settings by region (预研规划 第 5 节"渲染路线图"): the <c>post.*</c> keys of the .params are the scene's values,
/// each <see cref="PostZone"/> pulls them toward its own by its weight at the camera. Zones apply in ascending priority
/// (then by name), so a higher priority covers a lower one where both reach. Pure function of the camera position.
/// </summary>
public sealed class PostZones
{
    public static readonly PostZones None = new([]);

    private readonly PostZone[] _zones;

    public PostZones(IEnumerable<PostZone> zones)
    {
        _zones = [.. zones.OrderBy(zone => zone.Priority).ThenBy(zone => zone.Name, StringComparer.Ordinal)];
    }

    public IReadOnlyList<PostZone> Zones => _zones;

    /// <summary>The zones of <paramref name="scene"/> (none when null). Scale on the entity does not count.</summary>
    public static PostZones FromScene(ComposedScene? scene)
    {
        if (scene == null)
            return None;
        return new PostZones(scene.Each<PostZoneComponent>().Select(item => new PostZone(item.Entity.Name, item.Entity.World.Translation, Quaternion.CreateFromRotationMatrix(SceneTransform.WithoutScale(item.Entity.World)), item.Component.Size, item.Component.Blend, item.Component.Priority, Math.Clamp(item.Component.Vignette, 0f, 1f))));
    }

    /// <summary>Values at <paramref name="camera"/>, starting from the scene's <paramref name="vignette"/>.</summary>
    public PostBlend Blend(Vector3 camera, float vignette)
    {
        string? strongest = null;
        var strongestWeight = 0f;
        foreach (ref readonly var zone in _zones.AsSpan())
        {
            var weight = zone.Weight(camera);
            if (weight <= 0f)
                continue;
            vignette += (zone.Vignette - vignette) * weight;
            // Later zones cover earlier ones, so on a tie the later one is what the picture shows.
            if (weight >= strongestWeight)
            {
                strongest = zone.Name;
                strongestWeight = weight;
            }
        }
        return new PostBlend(vignette, strongest, strongestWeight);
    }
}
