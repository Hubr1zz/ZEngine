using Roslyn.Utilities;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>
/// Events of the creatures of a world that the engine derives from its state after a tick (<see cref="CreatureEvents"/>),
/// without the game: they go the same way as the game's own (<see cref="IPresentation.Event"/>). Only reads, so a world
/// sounds or not without a difference to its state or hash.
/// </summary>
public static class CreatureSounds
{
    /// <summary>A foot touched down, at its grip.</summary>
    public const string FootDown = "creature.foot_down";

    private const int MaxLimbs = 64;

    /// <summary>Tells <paramref name="show"/> the events of the last tick; call once after every tick.</summary>
    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public static void Post(World world, IPresentation show)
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
                    show.Event(FootDown, creature.Limbs.Limbs[foot.Limb].Grip, 1f, i * MaxLimbs + foot.Limb);
            }
        }
    }
}
