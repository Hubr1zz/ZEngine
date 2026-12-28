using System.Numerics;
using ZEngine.Core.Scenes;

namespace ZEngine.Audio;

// What a scene says about sound (docs/场景格式.md, docs/音频.md). Place and rotation come from the entity's transform, its
// scale does not count; sizes are full edge lengths. AudioScene.From reads them.

/// <summary>A space with its own reverb. See <see cref="ReverbZone"/>.</summary>
[Component("reverb_zone", Hint = "混响区：听者在里面时，声音带这个空间的混响")]
public record struct ReverbZoneComponent()
{
    [Field("size", Unit = "m", Min = 0, Hint = "盒子的边长")]
    public Vector3 Size = new(8f, 4f, 8f);

    [Field("fade", Unit = "m", Min = 0, Hint = "离开盒子多远后完全听不到")]
    public float Fade = 2f;

    [Field("priority", Hint = "几个区重叠时，大的盖住小的")]
    public int Priority = 0;

    [Field("preset", Hint = "混响预设；选 custom 才用下面四个数")]
    public ReverbPreset Preset = ReverbPreset.Room;

    [Field("wet", Min = 0, Max = 1, Hint = "混合比，0 没有混响（只在 custom 时生效）")]
    public float Wet = 0.3f;

    [Field("decay", Unit = "s", Min = 0.05, Max = 30, Hint = "尾音衰减 60 分贝要多久（只在 custom 时生效）")]
    public float Decay = 1.5f;

    [Field("damping", Min = 0, Max = 0.95, Hint = "高频衰减，越大越闷（只在 custom 时生效）")]
    public float Damping = 0.3f;

    [Field("pre_delay", Unit = "s", Min = 0, Max = 0.25, Hint = "原声之后多久才有混响（只在 custom 时生效）")]
    public float PreDelay = 0.02f;

    /// <summary>The numbers of the preset, or the component's own.</summary>
    public readonly ReverbSettings Settings => Preset == ReverbPreset.Custom ? new ReverbSettings(Wet, Decay, Damping, PreDelay) : ReverbPresets.At(Preset);
}

/// <summary>A space with a distinct echo, measured from the geometry or set by hand. See <see cref="EchoZone"/>.</summary>
[Component("echo_zone", Hint = "回声区：听者在里面时，声音有分得清的回声")]
public record struct EchoZoneComponent()
{
    [Field("size", Unit = "m", Min = 0, Hint = "盒子的边长")]
    public Vector3 Size = new(40f, 12f, 40f);

    [Field("fade", Unit = "m", Min = 0, Hint = "离开盒子多远后完全听不到")]
    public float Fade = 4f;

    [Field("priority", Hint = "几个区重叠时，大的盖住小的")]
    public int Priority = 0;

    [Field("auto", Hint = "自动：从中心量周围的几何，算出回声")]
    public bool Automatic = true;

    [Field("mix", Min = 0, Max = 1, Hint = "第一次重复的音量（自动时不用）")]
    public float Mix = 0.3f;

    [Field("delay", Unit = "s", Min = 0.02, Max = 2, Hint = "重复的间隔（自动时不用）")]
    public float Delay = 0.3f;

    [Field("decay", Min = 0, Max = 0.95, Hint = "每次重复剩下多少（自动时不用）")]
    public float Decay = 0.4f;
}

/// <summary>A sound that plays at the entity as long as the scene is loaded. See <see cref="SoundSource"/>.</summary>
[Component("sound_source", Hint = "声源：一直在这里放一个声音")]
public record struct SoundSourceComponent()
{
    [Field("sound", Asset = ".sound", Hint = "放哪个声音")]
    public string Sound = "";

    [Field("on", Hint = "开局就响；游戏可以在运行中开关")]
    public bool On = true;

    [Field("volume", Min = 0, Max = 1, Hint = "乘在 .sound 的音量上")]
    public float Volume = 1f;

    [Field("follow_rain", Hint = "只在下雨时响，雨越大越响（屋檐流水）")]
    public bool FollowsRain = false;
}

/// <summary>What a region sounds like as a whole; on the entity with the <c>region</c>. See <see cref="RegionSound"/>.</summary>
[Component("region_sound", Hint = "区域的声音：放哪首曲子，雨声听起来怎样。和 region 放在同一个实体上")]
public record struct RegionSoundComponent()
{
    [Field("music", Hint = "曲子的名字（audio/music/<名字>.music）；default 用 mix.params 的 audio.music，none 是不放")]
    public string Music = MusicTrack.Default;

    [Field("rain", Min = 0, Max = 1, Hint = "这里听得到多少雨声；深处的房间写 0")]
    public float Rain = 1f;

    [Field("sky", Hint = "雨声按露天还是屋里：auto 自己看头顶有没有东西，很高的屋顶写 roof")]
    public SkyMode Sky = SkyMode.Auto;
}
