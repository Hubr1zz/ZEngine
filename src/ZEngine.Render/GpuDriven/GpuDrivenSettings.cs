using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>
/// Tunables of the GPU-driven instance path (S5, docs/S5GPU驱动.md), read from <c>.params</c> like the rest of
/// <see cref="RenderSettings"/> (missing keys keep the defaults):
/// <c>gpu_driven.card_distance</c> (m, draw distance of dressing cards), <c>gpu_driven.occlusion</c> (0/1, depth-pyramid
/// occlusion), <c>gpu_driven.prepass</c> (0/1, cards in a depth prepass then G-buffer with depth Equal),
/// <c>gpu_driven.hiz_reset_distance</c> (m of camera movement in one frame that drops the pyramid history).
/// </summary>
public sealed class GpuDrivenSettings
{
    /// <summary>Static cull cell edge on the xz plane (m). Fixed: the layout is built once per scene.</summary>
    public const float CellSize = 8f;

    public float CardDistance { get; set; } = 200f;

    public bool Occlusion { get; set; } = true;

    public bool Prepass { get; set; } = true;

    public float HizResetDistance { get; set; } = 4f;

    /// <summary>Grass tunables (<c>grass.*</c>).</summary>
    public GrassSettings Grass { get; } = new();

    /// <summary>Shallow-water tunables (<c>water.*</c>).</summary>
    public WaterSettings Water { get; } = new();

    public void Apply(ParamFile file)
    {
        CardDistance = MathF.Max(file.GetFloat("gpu_driven.card_distance", CardDistance), 1f);
        Occlusion = file.GetFloat("gpu_driven.occlusion", Occlusion ? 1f : 0f) >= 0.5f;
        Prepass = file.GetFloat("gpu_driven.prepass", Prepass ? 1f : 0f) >= 0.5f;
        HizResetDistance = MathF.Max(file.GetFloat("gpu_driven.hiz_reset_distance", HizResetDistance), 0f);
        Grass.Apply(file);
        Water.Apply(file);
    }
}
