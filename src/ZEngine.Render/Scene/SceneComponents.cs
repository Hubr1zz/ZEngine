using System.Numerics;
using ZEngine.Core.Scenes;

namespace ZEngine.Render;

// The components rendering reads from a scene (docs/场景格式.md). Places come from the entity's transform, so an entity needs
// no position of its own here. Sizes of boxes are full edge lengths.

/// <summary>A punctual light at the entity, shining along its forward (-Z). See <see cref="Light"/> for units.</summary>
[Component("light", Hint = "灯：位置和朝向取实体的 transform")]
public record struct LightComponent()
{
    [Field("type", Hint = "平行光、点光或聚光")]
    public LightType Type = LightType.Point;

    [Field("color", Color = true, Min = 0, Hint = "线性颜色")]
    public Vector3 Color = Vector3.One;

    [Field("intensity", Min = 0, Hint = "点光和聚光是 cd，平行光是 lux")]
    public float Intensity = 1000f;

    [Field("range", Unit = "m", Min = 0, Hint = "照射距离，0 为不限")]
    public float Range = 0f;

    [Field("inner_cone", Unit = "deg", Min = 0, Max = 90, Hint = "聚光内锥半角")]
    public float InnerCone = 0f;

    [Field("outer_cone", Unit = "deg", Min = 0, Max = 90, Hint = "聚光外锥半角")]
    public float OuterCone = 45f;

    [Field("tint", Min = 0, Hint = "染色强度（D22）：0 只移动调色板查找位置")]
    public float Tint = 0f;

    [Field("vol_intensity", Min = 0, Hint = "在雾中的强度倍率")]
    public float VolIntensity = 1f;

    [Field("vol_range", Unit = "m", Min = 0, Hint = "在雾中的距离，0 为用照射距离")]
    public float VolRange = 0f;

    [Field("bounce_row", Hint = "反弹光倾向的调色板行名（D22）")]
    public string BounceRow = "";

    [Field("follow_sky", Hint = "代表天光的灯（天窗、洞口的补光）打开它：亮度乘天气档案的 probe.sky_intensity，夜里和下雨时跟着变暗，反弹光也一样。普通的灯保持关闭；主光只跟 sun.intensity")]
    public bool FollowSky = false;

    [Field("changes", Hint = "游戏会改这盏灯（开关、亮度、位置、朝向）时打开：载入时就打开实时间接光，不用等第一次改灯时才准备。只对点光和聚光有用；probe.realtime 写了 0 或 1 时不起作用，整份载入的场景也不起作用")]
    public bool Changes = false;

    [Field("scatter_intensity", Min = 0, Hint = "散射微光（cd）：光柱照亮周围的微弱光，不投影、不染色；0 为没有。开了 probe.realtime 时由光柱本身照亮，这里只起开关作用")]
    public float ScatterIntensity = 0f;

    [Field("scatter_radius", Unit = "m", Min = 0, Hint = "散射微光照到多远")]
    public float ScatterRadius = 8f;

    [Field("scatter_distance", Unit = "m", Min = 0, Hint = "散射微光的中心离灯多远，沿灯的朝向；一般放在光柱中段或落点")]
    public float ScatterDistance = 0f;
}

/// <summary>A camera at the entity, looking along its forward (-Z).</summary>
[Component("camera", Hint = "机位")]
public record struct CameraComponent()
{
    [Field("default", Hint = "场景打开时用这个机位")]
    public bool Default = false;
}

/// <summary>Draws a glTF file at the entity.</summary>
[Component("model", Hint = "glTF 模型")]
public record struct ModelComponent()
{
    [Field("source", Asset = ".glb .gltf", Hint = "模型文件")]
    public string Source = "";

    [Field("lights", Hint = "同时导入模型文件里的灯；灯已写成实体时关掉")]
    public bool Lights = false;

    [Field("cameras", Hint = "同时导入模型文件里的机位")]
    public bool Cameras = false;
}

/// <summary>A box mesh centred on the entity.</summary>
[Component("box", Hint = "盒子网格，中心在实体的位置")]
public record struct BoxComponent()
{
    [Field("size", Unit = "m", Min = 0, Hint = "边长")]
    public Vector3 Size = Vector3.One;

    [Field("material", Hint = "材质名，参数在场景同名的 .materials 文件里")]
    public string Material = "";
}

/// <summary>The game moves the model or box of the entity in a streamed world, for example a lift or a cart. It is not baked into the light.</summary>
[Component("movable", Hint = "可移动物体：流式世界里由游戏移动（吊笼、推车、大门），不烘焙进光照")]
public record struct MovableComponent()
{
    [Field("indirect", Hint = "挡住和反弹间接光（实时间接光会因此自动打开，probe.realtime = 0 时不起作用）；小东西关掉省开销")]
    public bool Indirect = true;
}

/// <summary>Square ground mesh from a height map, centred on the entity; one per scene. Read by <see cref="FieldScene"/>.</summary>
[Component("heightfield", Hint = "高度图地面，一个场景一块")]
public record struct HeightfieldComponent()
{
    [Field("size", Unit = "m", Min = 0.001, Hint = "边长")]
    public float Size = 64f;

    [Field("height_map", Asset = ".png", Hint = "角对齐采样，高度 = min + (R x 256 + G) / 65535 x (max - min)")]
    public string HeightMap = "";

    [Field("height_min", Unit = "m", Hint = "高度图 0 对应的高度")]
    public float HeightMin = 0f;

    [Field("height_max", Unit = "m", Hint = "高度图最大值对应的高度")]
    public float HeightMax = 1f;
}

/// <summary>GPU grass on the heightfield of the scene.</summary>
[Component("grass", Hint = "高度图地面上的草")]
public record struct GrassComponent()
{
    [Field("density_map", Asset = ".png", Hint = "R 密度，G 干枯程度（次行权重）")]
    public string DensityMap = "";

    [Field("grid", Min = 1, Max = 128, Hint = "每个 8 m 区块一边的候选草叶数")]
    public int Grid = 72;

    [Field("height_min", Unit = "m", Min = 0, Hint = "草叶最矮")]
    public float HeightMin = 0.3f;

    [Field("height_max", Unit = "m", Min = 0, Hint = "草叶最高")]
    public float HeightMax = 0.7f;

    [Field("width", Unit = "m", Min = 0, Hint = "草叶宽")]
    public float Width = 0.09f;

    [Field("bend", Hint = "叶尖下垂，以草叶高度为单位")]
    public float Bend = 0.25f;

    [Field("wind", Hint = "风的倍率")]
    public float Wind = 1f;

    [Field("wrap", Hint = "环绕光照，0 为普通 N·L")]
    public float Wrap = 0.5f;

    [Field("ring", Min = 1, Max = 101, Hint = "相机周围一边驻留的区块数，奇数")]
    public int Ring = 11;
}

/// <summary>Interactive shallow-water patch on the heightfield, centred on the entity; the entity's height is the water level.</summary>
[Component("water", Hint = "浅水区域，实体的高度是水面高度")]
public record struct WaterComponent()
{
    [Field("size", Unit = "m", Min = 0.001, Hint = "边长")]
    public float Size = 16f;

    [Field("resolution", Min = 4, Max = 512, Hint = "一边的格数")]
    public int Resolution = 128;
}

/// <summary>
/// Flat grassland with wind waves around the entity, whose height is the ground (docs/草浪.md); one per scene. The look is
/// the sheet.* keys of the scene's .params.
/// </summary>
[Component("grass_sheet", Hint = "风浪草地，实体的高度是地面高度；外观在场景 .params 的 sheet.* 里")]
public record struct GrassSheetComponent()
{
    [Field("size", Unit = "m", Min = 1, Hint = "长草区域的边长")]
    public float Size = 100f;

    [Field("ground_size", Unit = "m", Min = 1, Hint = "草地外同色平地的边长")]
    public float GroundSize = 300f;
}

/// <summary>A ball rolling on the heightfield along a circle around the entity (<see cref="ScriptedMover"/>); presentation only.</summary>
[Component("mover", Hint = "沿圆周滚动的球，只影响表现（压草、推水）")]
public record struct MoverComponent()
{
    [Field("radius", Unit = "m", Min = 0.001, Hint = "球半径")]
    public float Radius = 0.5f;

    [Field("path_radius", Unit = "m", Min = 0, Hint = "圆周半径")]
    public float PathRadius = 3f;

    [Field("period", Unit = "s", Min = 0.01, Hint = "一圈的时间")]
    public float Period = 8f;

    [Field("phase", Unit = "rad", Hint = "起始相位")]
    public float Phase = 0f;
}

/// <summary>Dressing (foliage cards, decals) generated for the model of the scene (<see cref="DressingFile"/>); world coordinates.</summary>
[Component("dressing", Hint = "装扮生成结果（植被卡片和贴花），世界坐标")]
public record struct DressingComponent()
{
    [Field("source", Asset = ".dressing", Hint = "装扮文件")]
    public string Source = "";
}

/// <summary>Spawns particles around the entity (<see cref="ParticleEmitter"/>). The entity name seeds the emitter.</summary>
[Component("emitter", Hint = "粒子发射器；实体名决定随机种子")]
public record struct EmitterComponent()
{
    [Field("type", Asset = ".particle", Hint = "粒子类型文件")]
    public string Type = "";

    [Field("shape", Hint = "point、box（用 size）、disc（用 radius）、line（到 end）")]
    public EmitterShape Shape = EmitterShape.Point;

    [Field("size", Unit = "m", Min = 0, Hint = "box 的边长")]
    public Vector3 Size = Vector3.One;

    [Field("radius", Unit = "m", Min = 0, Hint = "disc 的半径")]
    public float Radius = 0.5f;

    [Field("end", Unit = "m", Hint = "line 的终点，相对实体")]
    public Vector3 End = Vector3.UnitX;

    [Field("rate", Unit = "/s", Min = 0, Hint = "每秒数量，0 为关")]
    public float Rate = 10f;

    [Field("brightness", Min = 0, Hint = "亮度倍率")]
    public float Brightness = 1f;
}

/// <summary>Moves particles inside and near a volume around the entity (<see cref="ParticleWind"/>).</summary>
[Component("wind_volume", Hint = "风体积，只影响粒子")]
public record struct WindVolumeComponent()
{
    [Field("shape", Hint = "box（用 size）或 sphere（用 radius）")]
    public WindShape Shape = WindShape.Box;

    [Field("size", Unit = "m", Min = 0, Hint = "box 的边长")]
    public Vector3 Size = new(4f);

    [Field("radius", Unit = "m", Min = 0, Hint = "sphere 的半径")]
    public float Radius = 2f;

    [Field("falloff", Unit = "m", Min = 0, Hint = "体积外的衰减距离")]
    public float Falloff = 1f;

    [Field("velocity", Unit = "m/s", Hint = "风速，世界方向")]
    public Vector3 Velocity = Vector3.Zero;

    [Field("turbulence", Unit = "m/s", Min = 0, Hint = "阵风强度")]
    public float Turbulence = 0f;
}

/// <summary>Shape at the entity that only particles collide with (<see cref="ParticleCollider"/>).</summary>
[Component("particle_collider", Hint = "只挡粒子的形状")]
public record struct ParticleColliderComponent()
{
    [Field("shape", Hint = "plane（用 normal）、box（用 size）或 sphere（用 radius）")]
    public ColliderKind Shape = ColliderKind.Plane;

    [Field("normal", Hint = "plane 的法线")]
    public Vector3 Normal = Vector3.UnitY;

    [Field("size", Unit = "m", Min = 0, Hint = "box 的边长")]
    public Vector3 Size = Vector3.One;

    [Field("radius", Unit = "m", Min = 0, Hint = "sphere 的半径")]
    public float Radius = 0.5f;
}

/// <summary>Makes its surroundings wetter or drier (<see cref="MoistureSource"/>); also read by testbed/greybox/dress_a2_shaft.py.</summary>
[Component("moisture_source", Hint = "潮湿源：驱动苔藓、锈、植被和贴花的分布")]
public record struct MoistureSourceComponent()
{
    [Field("shape", Hint = "plane（用 normal）、point 或 segment（到 end）")]
    public MoistureKind Shape = MoistureKind.Point;

    [Field("normal", Hint = "plane 的法线")]
    public Vector3 Normal = Vector3.UnitY;

    [Field("end", Unit = "m", Hint = "segment 的终点，相对实体")]
    public Vector3 End = Vector3.UnitX;

    [Field("radius", Unit = "m", Min = 0.001, Hint = "影响半径")]
    public float Radius = 2f;

    [Field("delta", Min = -1, Hint = "大于 0 变湿，小于 0 变干")]
    public float Delta = 0.5f;
}

/// <summary>On the entity of a region: the palettes shown in it instead of scene.palette_open and scene.palette_closed of the .params (<see cref="RegionPalettes"/>).</summary>
[Component("palette", Hint = "区域自己的调色板；没有它的区域用世界的默认调色板")]
public record struct PaletteComponent()
{
    [Field("open", Asset = ".palette", Hint = "百叶打开时的调色板；空着用世界的默认调色板")]
    public string Open = "";

    [Field("closed", Asset = ".palette", Hint = "百叶关闭时的调色板；空着和打开时相同")]
    public string Closed = "";

    [Field("blend", Unit = "m", Min = 0, Hint = "和相邻区域之间过渡带的完整宽度，0 是硬切；两侧不同时取较小的")]
    public float Blend = 2f;
}

/// <summary>
/// On the entity of a region: the region's own moisture.base and moisture.height instead of those of the world's .params
/// (docs/雨淋潮湿.md 12.3). Only streamed worlds read it.
/// </summary>
[Component("region_moisture", Hint = "区域自己的潮湿底数；没有它的区域用世界的默认值")]
public record struct RegionMoistureComponent()
{
    [Field("base", Min = 0, Max = 1, Hint = "潮湿源之外的底数，0 干 1 湿")]
    public float Base = 0.3f;

    [Field("height", Hint = "随高度的变化：低处高度、高处高度（米，世界坐标）、低处倍数、高处倍数")]
    public Vector4 Height = new(0f, 10f, 1f, 1f);
}

/// <summary>Raises or lowers the puddle potential around the entity (docs/雨淋潮湿.md).</summary>
[Component("puddle_mask", Hint = "积水遮罩：局部增加或减少积水")]
public record struct PuddleMaskComponent()
{
    [Field("radius", Unit = "m", Min = 0.001, Hint = "水平半径")]
    public float Radius = 1f;

    [Field("delta", Hint = "大于 0 更容易积水，小于 0 更干")]
    public float Delta = 0.5f;
}

/// <summary>A box in which post settings differ from the scene's post.* values (<see cref="PostZone"/>); scale does not count.</summary>
[Component("post_zone", Hint = "后处理区：相机在里面时，画面用这里的后处理数值")]
public record struct PostZoneComponent()
{
    [Field("size", Unit = "m", Min = 0, Hint = "盒子的边长")]
    public Vector3 Size = new(8f, 4f, 8f);

    [Field("blend", Unit = "m", Min = 0, Hint = "离开盒子多远后完全不起作用")]
    public float Blend = 2f;

    [Field("priority", Hint = "几个区重叠时，大的盖住小的")]
    public int Priority = 0;

    [Field("vignette", Min = 0, Max = 1, Hint = "暗角强度，0 没有暗角")]
    public float Vignette = 0.4f;
}
