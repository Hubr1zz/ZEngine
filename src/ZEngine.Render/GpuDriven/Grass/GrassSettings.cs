using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>
/// Grass tunables (S5, docs/S5GPU驱动.md 4), read from <c>.params</c> (missing keys keep the defaults):
/// <c>grass.max_distance</c> (m, last blade; clamped to the resident ring), <c>grass.thin_start</c> (m, thinning starts:
/// keep falls linearly to 0 at max_distance, survivors widen by 1/sqrt(keep) up to 2.5x), <c>grass.fade_width</c> (keep
/// band drawn dithered before a blade disappears), <c>grass.interaction</c> (0/1), <c>grass.push</c> (m, sideways tip push
/// at a mover's centre), <c>grass.flatten</c> (0..1, height lost under a mover), <c>grass.recover_seconds</c> (time
/// constant of the displacement decay), <c>grass.interaction_extent</c> (m, edge of the displacement window).
/// </summary>
public sealed class GrassSettings
{
    public float MaxDistance { get; set; } = 40f;

    public float ThinStart { get; set; } = 12f;

    public float FadeWidth { get; set; } = 0.1f;

    public bool Interaction { get; set; } = true;

    public float Push { get; set; } = 0.35f;

    public float Flatten { get; set; } = 0.6f;

    public float RecoverSeconds { get; set; } = 1.5f;

    public float InteractionExtent { get; set; } = 32f;

    public void Apply(ParamFile file)
    {
        MaxDistance = MathF.Max(file.GetFloat("grass.max_distance", MaxDistance), 1f);
        ThinStart = Math.Clamp(file.GetFloat("grass.thin_start", ThinStart), 0f, MaxDistance);
        FadeWidth = Math.Clamp(file.GetFloat("grass.fade_width", FadeWidth), 0f, 1f);
        Interaction = file.GetFloat("grass.interaction", Interaction ? 1f : 0f) >= 0.5f;
        Push = Math.Clamp(file.GetFloat("grass.push", Push), 0f, 2f);
        Flatten = Math.Clamp(file.GetFloat("grass.flatten", Flatten), 0f, 1f);
        RecoverSeconds = Math.Clamp(file.GetFloat("grass.recover_seconds", RecoverSeconds), 0.05f, 60f);
        InteractionExtent = Math.Clamp(file.GetFloat("grass.interaction_extent", InteractionExtent), 4f, 256f);
    }
}
