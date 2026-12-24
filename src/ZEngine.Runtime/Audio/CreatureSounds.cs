using ZEngine.Audio;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>
/// Sound events of the creatures of a world, derived from its state after a tick (<see cref="CreatureEvents"/>). Only
/// reads, so a world sounds or not without a difference to its state or hash.
/// </summary>
public static class CreatureSounds
{
    /// <summary>A foot touched down, at its grip.</summary>
    public const string FootDown = "creature.foot_down";

    private const int MaxLimbs = 64;

    /// <summary>Posts the events of the last tick; call once after every tick.</summary>
    public static void Post(World world, AudioSystem audio)
    {
        if (world.Get<CreatureField>() is not { } field)
            return;
        Span<FootEvent> events = stackalloc FootEvent[MaxLimbs];
        for (var i = 0; i < field.Creatures.Length; i++)
        {
            if (!field.IsEntity(i))
                continue;
            var creature = field.Creatures[i];
            foreach (var foot in events[..CreatureEvents.FootEvents(creature, events)])
            {
                if (foot.Down)
                    audio.Post(new SoundEvent(FootDown, world.Tick, i * MaxLimbs + foot.Limb, creature.Limbs.Limbs[foot.Limb].Grip));
            }
        }
    }
}
