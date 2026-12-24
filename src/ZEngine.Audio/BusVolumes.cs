namespace ZEngine.Audio;

/// <summary>One volume per bus and one for everything, each 0..1.</summary>
public readonly record struct BusVolumes(float Master, float Music, float Ambient, float Effects, float Interface)
{
    public static BusVolumes Full { get; } = new(1f, 1f, 1f, 1f, 1f);
}
