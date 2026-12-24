using ZEngine.Core.Scenes;

namespace ZEngine.Games.Proto;

// The game's own components: registered by ProtoGame.RegisterComponents, unknown to the engine.

/// <summary>Behavior file of a creature. Creatures with the same body share one behavior.</summary>
[Component("behavior", Hint = "生物的行为文件；同一种身体共用一份")]
public record struct BehaviorComponent()
{
    [Field("source", Asset = ".params", Hint = "行为文件")]
    public string Source = "";
}

/// <summary>A scripted autopilot goal of a creature, at the first surface below the entity.</summary>
[Component("goal", Hint = "生物依次走过的目标点")]
public record struct GoalComponent()
{
    [Field("creature", Hint = "走向这里的生物")]
    public EntityRef Creature = default;

    [Field("order", Min = 0, Hint = "先后顺序，从小到大")]
    public int Order = 0;
}

/// <summary>Makes a creature navigate (needs <see cref="Simulation.NavigationComponent"/>): after another creature, or to the surface near any other entity.</summary>
[Component("chaser", Hint = "用寻路追逐一个生物，或走到一个实体旁的表面")]
public record struct ChaserComponent()
{
    [Field("target", Hint = "追逐的生物，或作为目的地的实体")]
    public EntityRef Target = default;
}

/// <summary>Adds creatures at random places around the world origin, cycling through the scene's bodies; one per scene.</summary>
[Component("crowd", Hint = "在原点周围随机放一群生物，轮流用场景里的各种身体")]
public record struct CrowdComponent()
{
    [Field("count", Min = 0, Hint = "数量")]
    public int Count = 10;

    [Field("seed", Hint = "摆放的随机种子")]
    public ulong Seed = 0;

    [Field("spread", Unit = "m", Min = 0, Hint = "离原点最远多少")]
    public float Spread = 4f;

    [Field("target", Hint = "全体追逐的生物，需要寻路；none 为各走各的")]
    public EntityRef Target = default;
}
