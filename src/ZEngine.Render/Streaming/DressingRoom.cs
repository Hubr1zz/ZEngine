namespace ZEngine.Render;

/// <summary>
/// Room kept for the dressing of a streamed world (<see cref="Scene.DressingRoom"/>): workgroups of
/// <see cref="InstanceLayout.GroupSize"/> cards per kind, and decals.
/// </summary>
public sealed record DressingRoom(int FlatGroups, int CardGroups, int HangGroups, int Decals)
{
    /// <summary>Of all kinds.</summary>
    public int Groups => FlatGroups + CardGroups + HangGroups;

    public int GroupsOf(InstanceKind kind) => kind switch
    {
        InstanceKind.Flat => FlatGroups,
        InstanceKind.Card => CardGroups,
        InstanceKind.Hang => HangGroups,
        _ => 0,
    };

    public static DressingRoom operator +(DressingRoom a, DressingRoom b) => new(a.FlatGroups + b.FlatGroups, a.CardGroups + b.CardGroups, a.HangGroups + b.HangGroups, a.Decals + b.Decals);
}
