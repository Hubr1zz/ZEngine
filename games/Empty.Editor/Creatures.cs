using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Editor;
using ZEngine.Simulation;
using ZEngine.Tools.Kit;

namespace ZEngine.Games.Empty.Editor;

/// <summary>Asset panel: the creatures of the empty game.</summary>
public static class CreatureItems
{
    private const string Group = "生物";

    [AssetItem("player", "玩家", Group, Icon = UiIcon.Gamepad)]
    public static string Player(SceneEdit edit, Matrix4x4 world)
    {
        if (edit.Scene.Each<PlayerComponent>().Any())
            throw new EditRefusedException("已经有玩家了，只能有一个");
        var id = Creature(edit, "player", world);
        edit.AddComponent(id, "player");
        return id;
    }

    [AssetItem("wanderer", "漫步的生物", Group, Icon = UiIcon.Creature)]
    public static string Wanderer(SceneEdit edit, Matrix4x4 world)
    {
        var id = Creature(edit, "wanderer", world);
        edit.AddComponent(id, "wander");
        return id;
    }

    private static string Creature(SceneEdit edit, string name, Matrix4x4 world)
    {
        var id = edit.Add(name, null, world);
        edit.Set(id, "creature", "plan", EmptyGame.LizardPlan, human: false);
        return id;
    }
}

/// <summary>Viewport: says which creature the player steers.</summary>
public sealed class PlayerGizmo : IGizmo<PlayerComponent>
{
    public void Draw(GizmoContext gizmo, in PlayerComponent player) => gizmo.Label("玩家");
}

/// <summary>Viewport: how far a creature walks from its start.</summary>
public sealed class WanderGizmo : IGizmo<WanderComponent>
{
    public void Draw(GizmoContext gizmo, in WanderComponent wander)
    {
        if (gizmo.Selected)
            gizmo.Circle(Vector3.Zero, Vector3.UnitY, wander.Radius, gizmo.Theme.TextPrimary);
    }
}
