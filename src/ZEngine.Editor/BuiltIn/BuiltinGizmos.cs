using System.Numerics;
using ZEngine.Render;
using ZEngine.Simulation;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

internal sealed class LightGizmo : IGizmo<LightComponent>
{
    public void Draw(GizmoContext gizmo, in LightComponent light)
    {
        var color = gizmo.Theme.DataLight;
        gizmo.Icon(light.Type == LightType.Directional ? UiIcon.Sun : UiIcon.Light, color);
        if (!gizmo.Selected)
            return;
        var range = light.Range > 0f ? light.Range : 2f;
        switch (light.Type)
        {
            case LightType.Directional:
                gizmo.Arrow(new Vector3(0f, 0f, -2f), color);
                break;
            case LightType.Spot:
                gizmo.Cone(range, light.OuterCone, color);
                break;
            default:
                if (light.Range > 0f)
                    gizmo.Sphere(range, color);
                break;
        }
        if (light.ScatterIntensity <= 0f)
            return;
        var center = new Vector3(0f, 0f, -light.ScatterDistance);
        gizmo.Line(Vector3.Zero, center, color, dashed: true);
        gizmo.Sphere(light.ScatterRadius, color, center);
    }
}

internal sealed class CameraGizmo : IGizmo<CameraComponent>
{
    public void Draw(GizmoContext gizmo, in CameraComponent camera)
    {
        var color = gizmo.Theme.TextPrimary;
        gizmo.Icon(UiIcon.Camera, color);
        if (!gizmo.Selected)
            return;
        // The picture one meter ahead.
        var corner = new Vector3(0.8f, 0.45f, -1f);
        for (var i = 0; i < 4; i++)
        {
            var from = corner * new Vector3(i is 0 or 3 ? -1f : 1f, i < 2 ? -1f : 1f, 1f);
            var to = corner * new Vector3(i is 2 or 3 ? -1f : 1f, i is 0 or 3 ? -1f : 1f, 1f);
            gizmo.Line(from, to, color);
            gizmo.Line(Vector3.Zero, from, color);
        }
    }
}

internal sealed class EmitterGizmo : IGizmo<EmitterComponent>
{
    public void Draw(GizmoContext gizmo, in EmitterComponent emitter)
    {
        var color = gizmo.Theme.TextPrimary;
        gizmo.Icon(UiIcon.Particles, color);
        if (!gizmo.Selected)
            return;
        switch (emitter.Shape)
        {
            case EmitterShape.Box:
                gizmo.Box(emitter.Size * gizmo.Scale, color);
                gizmo.SizeHandles("emitter", "size", emitter.Size, color, scaled: true);
                break;
            case EmitterShape.Disc:
                gizmo.Circle(Vector3.Zero, Vector3.UnitY, emitter.Radius, color);
                break;
            case EmitterShape.Line:
                gizmo.Line(Vector3.Zero, emitter.End * gizmo.Scale, color);
                break;
        }
    }
}

internal sealed class WindGizmo : IGizmo<WindVolumeComponent>
{
    public void Draw(GizmoContext gizmo, in WindVolumeComponent wind)
    {
        var color = gizmo.Theme.DataWater;
        gizmo.Icon(UiIcon.Wind, color);
        if (!gizmo.Selected)
            return;
        gizmo.Arrow(wind.Velocity, color);
        if (wind.Shape == WindShape.Sphere)
        {
            gizmo.Sphere(wind.Radius, color);
            return;
        }
        gizmo.Box(wind.Size * gizmo.Scale, color);
        gizmo.SizeHandles("wind_volume", "size", wind.Size, color, scaled: true);
    }
}

internal sealed class PuddleGizmo : IGizmo<PuddleMaskComponent>
{
    public void Draw(GizmoContext gizmo, in PuddleMaskComponent puddle)
    {
        var color = gizmo.Theme.DataPuddle;
        gizmo.Icon(UiIcon.Water, color);
        if (gizmo.Selected)
            gizmo.Circle(Vector3.Zero, Vector3.UnitY, puddle.Radius, color);
    }
}

internal sealed class MoistureGizmo : IGizmo<MoistureSourceComponent>
{
    public void Draw(GizmoContext gizmo, in MoistureSourceComponent source)
    {
        var color = gizmo.Theme.DataWater;
        gizmo.Icon(UiIcon.Water, color);
        if (!gizmo.Selected)
            return;
        if (source.Shape == MoistureKind.Plane)
        {
            gizmo.Arrow(source.Normal, color);
            return;
        }
        gizmo.Sphere(source.Radius, color);
        if (source.Shape == MoistureKind.Segment)
            gizmo.Line(Vector3.Zero, source.End, color);
    }
}

internal sealed class ColliderGizmo : IGizmo<ParticleColliderComponent>
{
    public void Draw(GizmoContext gizmo, in ParticleColliderComponent collider)
    {
        var color = gizmo.Theme.TextSecondary;
        gizmo.Icon(UiIcon.Cube, color);
        if (!gizmo.Selected)
            return;
        switch (collider.Shape)
        {
            case ColliderKind.Box:
                gizmo.Box(collider.Size * gizmo.Scale, color);
                gizmo.SizeHandles("particle_collider", "size", collider.Size, color, scaled: true);
                break;
            case ColliderKind.Sphere:
                gizmo.Sphere(collider.Radius, color);
                break;
            default:
                gizmo.Arrow(collider.Normal, color);
                break;
        }
    }
}

/// <summary>Where a creature starts and which way it looks; its body exists only while playing.</summary>
internal sealed class CreatureGizmo : IGizmo<CreatureComponent>
{
    public void Draw(GizmoContext gizmo, in CreatureComponent creature)
    {
        var color = gizmo.Theme.TextPrimary;
        gizmo.Icon(UiIcon.Creature, color, new Vector3(0f, 0.25f, 0f));
        gizmo.Circle(Vector3.Zero, Vector3.UnitY, 0.3f, color);
        gizmo.Arrow(new Vector3(0f, 0f, -0.6f), color);
    }
}

/// <summary>The solid of a streamed world, where it is not the picture itself.</summary>
internal sealed class SolidGizmo : IGizmo<ColliderComponent>
{
    public void Draw(GizmoContext gizmo, in ColliderComponent collider)
    {
        if (!gizmo.Selected || collider.Shape != ColliderShape.Box || (gizmo.Entity.TryGet<BoxComponent>(out var box) && box.Size == collider.Size))
            return;
        gizmo.Box(collider.Size * gizmo.Scale, gizmo.Theme.TextSecondary, default, true);
        gizmo.SizeHandles("collider", "size", collider.Size, gizmo.Theme.TextSecondary, scaled: true);
    }
}

/// <summary>With the scale tool the faces of a selected box can be dragged; the mesh itself is the picture.</summary>
internal sealed class BoxGizmo : IGizmo<BoxComponent>
{
    public void Draw(GizmoContext gizmo, in BoxComponent box)
    {
        if (gizmo.IsScaling)
            gizmo.SizeHandles("box", "size", box.Size, gizmo.Theme.Accent, scaled: true);
    }
}

/// <summary>A node of the graph creatures without a body travel on: a mark with its tag.</summary>
internal sealed class OffscreenNodeGizmo : IGizmo<OffscreenNodeComponent>
{
    public void Draw(GizmoContext gizmo, in OffscreenNodeComponent node)
    {
        gizmo.Icon(UiIcon.Link, gizmo.Theme.DataEcho);
        if (gizmo.Selected)
            gizmo.Label(node.Tag);
    }
}

/// <summary>The two radii of the abstract form, shown around the entity as they will be around the player.</summary>
internal sealed class OffscreenGizmo : IGizmo<OffscreenComponent>
{
    public void Draw(GizmoContext gizmo, in OffscreenComponent offscreen)
    {
        gizmo.Icon(UiIcon.Creature, gizmo.Theme.DataEcho);
        if (!gizmo.Selected)
            return;
        gizmo.Circle(Vector3.Zero, Vector3.UnitY, offscreen.MaterializeRadius, gizmo.Theme.Success);
        gizmo.Circle(Vector3.Zero, Vector3.UnitY, offscreen.AbstractRadius, gizmo.Theme.TextMuted);
    }
}
