namespace ZEngine.Core;

/// <summary>
/// How a world is cut into cells and when the simulation asks for them (docs/引擎MVP架构.md 2.2), from the
/// <c>stream.*</c> keys of a <see cref="Scenes.WorldFile"/>. All of it decides simulation results.
/// </summary>
public readonly record struct WorldStreamSettings(float Cell, float ActiveRadius, float FocusSpeed, float KeepMargin, int ActivationTicks)
{
    public const int DefaultActivationTicks = 60;
    public const float MinCell = 4f;
    public const float MaxCell = 256f;

    public static WorldStreamSettings Default { get; } = new(16f, 8f, 10f, 8f, DefaultActivationTicks);

    /// <summary>
    /// Every cell is active from the first tick and none is ever released, wherever the focus is: a world small enough to
    /// keep whole (one scene file opened as a world of one region, docs/场景与世界合一.md 2.2). No <c>.world</c> text says so;
    /// the radii and ticks are then not read.
    /// </summary>
    public bool IsResident { get; init; }

    /// <summary>The settings of a world that is kept whole, cut into cells of <paramref name="cell"/> m.</summary>
    public static WorldStreamSettings Resident(float cell = 16f) => Default with { Cell = cell, IsResident = true };

    /// <summary>
    /// Cells this close to the focus are requested: what must be active around the focus plus the way it can cover before a
    /// request becomes active, so ordinary movement never meets a cell that is not active yet.
    /// </summary>
    public float RequestRadius(int tickRate) => ActiveRadius + FocusSpeed * ActivationTicks / tickRate;

    /// <summary>Cells farther than this are released; the margin keeps walking to and fro at the edge from reloading.</summary>
    public float KeepRadius(int tickRate) => RequestRadius(tickRate) + KeepMargin;

    /// <summary>The first value out of range, or null.</summary>
    public string? Problem()
    {
        if (!(Cell >= MinCell && Cell <= MaxCell))
            return $"stream.cell must be {MinCell}..{MaxCell}";
        if (!(ActiveRadius > 0f && ActiveRadius <= 1000f))
            return "stream.active_radius must be above 0 and at most 1000";
        if (!(FocusSpeed >= 0f && FocusSpeed <= 1000f))
            return "stream.focus_speed must be 0..1000";
        if (!(KeepMargin >= 0f && KeepMargin <= 1000f))
            return "stream.keep_margin must be 0..1000";
        if (ActivationTicks is < 1 or > 3600)
            return "stream.activation_ticks must be 1..3600";
        return null;
    }
}
