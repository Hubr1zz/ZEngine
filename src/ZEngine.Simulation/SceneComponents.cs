using System.Numerics;
using ZEngine.Core.Scenes;

namespace ZEngine.Simulation;

// The components the simulation reads from a scene (docs/场景格式.md). Places come from the entity's transform; sizes of
// boxes are full edge lengths.

/// <summary>The procedural ground, centred on the world origin; one per scene. See <see cref="TerrainDesc"/>.</summary>
[Component("terrain", Hint = "程序生成的地面，中心在世界原点")]
public record struct TerrainComponent()
{
    [Field("seed", Hint = "起伏的随机种子")]
    public ulong Seed = 0;

    [Field("size", Unit = "m", Min = 0, Hint = "边长")]
    public float Size = 16f;

    [Field("cell", Unit = "m", Min = 0, Hint = "网格间距")]
    public float Cell = 0.25f;

    [Field("amplitude", Unit = "m", Min = 0, Hint = "起伏高度，0 为平地")]
    public float Amplitude = 0f;

    [Field("frequency", Unit = "1/m", Min = 0, Hint = "每米起伏次数")]
    public float Frequency = 0.4f;

    [Field("octaves", Min = 1, Max = 8, Hint = "叠加层数")]
    public int Octaves = 2;
}

/// <summary>An axis-aligned box standing on the terrain, centred on the entity. See <see cref="TerrainBlock"/>.</summary>
[Component("terrain_block", Hint = "地形上的方块，不能旋转")]
public record struct TerrainBlockComponent()
{
    [Field("size", Unit = "m", Min = 0, Hint = "边长")]
    public Vector3 Size = Vector3.One;
}

public enum ColliderShape
{
    /// <summary>A box of <see cref="ColliderComponent.Size"/>.</summary>
    Box,
    /// <summary>The triangles of the entity's model.</summary>
    Model,
}

/// <summary>
/// Solid for the simulation in a streamed world (docs/场景格式.md 第 9 节), centred on the entity; may be turned and scaled.
/// Cells of the world hold the solids that reach into them (<see cref="WorldStream"/>).
/// </summary>
[Component("collider", Hint = "碰撞体，只在流式世界（.world）里读")]
public record struct ColliderComponent()
{
    [Field("shape", Hint = "box（用 size）或 model（用本实体的模型的三角形）")]
    public ColliderShape Shape = ColliderShape.Box;

    [Field("size", Unit = "m", Min = 0, Hint = "box 的边长")]
    public Vector3 Size = Vector3.One;
}

/// <summary>Turns surface navigation on; one per scene. See <see cref="NavBuildParams"/> and <see cref="NavBudgetParams"/>.</summary>
[Component("navigation", Hint = "表面寻路的构建参数和每 tick 预算")]
public record struct NavigationComponent()
{
    [Field("cell", Unit = "m", Min = 0.02, Max = 4, Hint = "体素边长，即寻路节点间距")]
    public float Cell = 0.25f;

    [Field("chunk", Unit = "m", Min = 0.16, Max = 512, Hint = "导航区块边长，须为 4 个体素的整数倍；流式世界里改用格子边长")]
    public float Chunk = 16f;

    [Field("portal", Min = 1, Max = 128, Hint = "区块边界上每多少个体素共用一个出入口")]
    public int Portal = 4;

    [Field("ground_min_up", Min = 0, Max = 1, Hint = "法线 Y 不低于它算地面")]
    public float GroundMinUp = 0.7f;

    [Field("ceiling_max_up", Min = -1, Max = 0, Hint = "法线 Y 不高于它算天花板")]
    public float CeilingMaxUp = -0.7f;

    [Field("flat_dot", Min = 0, Max = 1, Hint = "相邻法线点积不低于它算同一表面")]
    public float FlatDot = 0.85f;

    [Field("min_drop", Unit = "m", Min = 0, Hint = "最短的下落连接")]
    public float MinDrop = 0.5f;

    [Field("max_drop", Unit = "m", Min = 0, Hint = "最长的下落连接")]
    public float MaxDrop = 4f;

    [Field("budget_expansions", Min = 1, Hint = "每 tick 展开的节点总数")]
    public int BudgetExpansions = 2000;

    [Field("budget_urgent", Min = 1, Hint = "急需路径的生物每次分到的节点数")]
    public int BudgetUrgent = 400;

    [Field("budget_background", Min = 0, Hint = "其余生物每次分到的节点数")]
    public int BudgetBackground = 100;
}

/// <summary>Another grid for surface navigation, with voxels of its own, for bodies too big for the main one. See <see cref="NavGridParams"/>.</summary>
[Component("navigation_grid", Hint = "寻路的另一档网格：给体型大的生物用的粗体素；生物文件用 creature.nav.grid 选")]
public record struct NavigationGridComponent()
{
    [Field("name", Hint = "档名，小写字母、数字和下划线；main 是 navigation 组件那一档，不能用")]
    public string Name = "big";

    [Field("cell", Unit = "m", Min = 0.02, Max = 4, Hint = "体素边长；这一档能分辨的最大身体半径是它的 4 倍")]
    public float Cell = 0.5f;

    [Field("portal", Min = 1, Max = 128, Hint = "区块边界上每多少个体素共用一个出入口")]
    public int Portal = 4;
}

/// <summary>A node of the graph creatures in abstract form travel on, at the entity. See <see cref="OffscreenGraph"/>.</summary>
[Component("offscreen_node", Hint = "镜头外的生物走的节点（路点、巢穴等），同一区域内的节点互相连通")]
public record struct OffscreenNodeComponent()
{
    [Field("tag", Hint = "游戏用来区分节点用途的名字，如 waypoint、den；小写字母、数字和下划线")]
    public string Tag = "waypoint";
}

/// <summary>When creatures change between their body and the abstract form; one per scene. See <see cref="OffscreenSetup"/>.</summary>
[Component("offscreen", Hint = "镜头外抽象模拟：场景里有它才启用，远离焦点的生物改在节点图上走")]
public record struct OffscreenComponent()
{
    [Field("materialize_radius", Unit = "m", Min = 0, Hint = "离焦点这么近的抽象生物得到身体；加 2 m 不能超过流式启用半径")]
    public float MaterializeRadius = 6f;

    [Field("abstract_radius", Unit = "m", Min = 0, Hint = "离焦点超过它的生物变回抽象形态；不小于实体化半径")]
    public float AbstractRadius = 8f;

    [Field("interval", Min = 1, Max = 6000, Hint = "抽象形态每多少 tick 推进一次，各生物按编号错开")]
    public int Interval = 10;

    [Field("meet_distance", Unit = "m", Min = 0, Hint = "同一条边上相距不超过它的两只抽象生物算相遇")]
    public float MeetDistance = 1f;
}

/// <summary>A creature that starts at the entity, facing its yaw. On a terrain only x and z count: it stands on the surface below. In a streamed world the entity is the place its feet stand on.</summary>
[Component("creature", Hint = "生物的出生点，朝向取实体的偏航")]
public record struct CreatureComponent()
{
    [Field("plan", Asset = ".params", Hint = "身体文件")]
    public string Plan = "";

    [Field("order", Hint = "生物序号按它从小到大排，相同时按实体标识")]
    public int Order = 0;
}
