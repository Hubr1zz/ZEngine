using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>
/// Shallow-water tunables (S5, docs/S5GPU驱动.md 7), read from <c>.params</c> (missing keys keep the defaults):
/// <c>water.simulate</c> (0/1; 0 freezes the surface), <c>water.substeps</c> (simulation steps per frame, fixed 1/60 s
/// frame), <c>water.damping</c> (1/s, decay rate of the pipe flows), <c>water.absorb</c> (1/m, light absorption along the
/// view ray), <c>water.edge_fade</c> (m of depth over which the shore fades in).
/// </summary>
public sealed class WaterSettings
{
    public bool Simulate { get; set; } = true;

    public int Substeps { get; set; } = 4;

    public float Damping { get; set; } = 0.4f;

    public float Absorb { get; set; } = 2.5f;

    public float EdgeFade { get; set; } = 0.03f;

    public void Apply(ParamFile file)
    {
        Simulate = file.GetFloat("water.simulate", Simulate ? 1f : 0f) >= 0.5f;
        Substeps = (int)Math.Clamp(file.GetFloat("water.substeps", Substeps), 1f, 16f);
        Damping = Math.Clamp(file.GetFloat("water.damping", Damping), 0f, 20f);
        Absorb = Math.Clamp(file.GetFloat("water.absorb", Absorb), 0f, 100f);
        EdgeFade = Math.Clamp(file.GetFloat("water.edge_fade", EdgeFade), 0.001f, 1f);
    }
}
