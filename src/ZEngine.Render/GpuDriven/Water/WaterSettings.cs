using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>
/// Shallow-water tunables (S5, docs/S5GPU驱动.md 7), read from <c>.params</c> (missing keys keep the defaults):
/// <c>water.simulate</c> (0/1; 0 freezes the surface), <c>water.substeps</c> (simulation steps per frame, fixed 1/60 s
/// frame), <c>water.damping</c> (1/s, decay rate of the pipe flows), <c>water.absorb</c> (1/m, light absorption along the
/// view ray), <c>water.edge_fade</c> (m of depth over which the shore fades in). Planar reflection:
/// <c>water.reflection</c> (0/1, off by default), <c>water.reflection_divisor</c> (1 = resolution of the picture, 2 = half, the default),
/// <c>water.reflection_lod</c> (levels of detail coarser than the picture), <c>water.reflectivity</c> (share reflected at a
/// view straight down; 0.02 = water), <c>water.reflection_distort</c> (m the reflected point moves per unit of normal tilt).
/// </summary>
public sealed class WaterSettings
{
    public bool Simulate { get; set; } = true;

    public int Substeps { get; set; } = 4;

    public float Damping { get; set; } = 0.4f;

    public float Absorb { get; set; } = 2.5f;

    public float EdgeFade { get; set; } = 0.03f;

    public bool Reflection { get; set; }

    public int ReflectionDivisor { get; set; } = 2;

    public int ReflectionLod { get; set; }

    public float Reflectivity { get; set; } = 0.02f;

    public float ReflectionDistort { get; set; } = 1f;

    public void Apply(ParamFile file)
    {
        Simulate = file.GetFloat("water.simulate", Simulate ? 1f : 0f) >= 0.5f;
        Substeps = (int)Math.Clamp(file.GetFloat("water.substeps", Substeps), 1f, 16f);
        Damping = Math.Clamp(file.GetFloat("water.damping", Damping), 0f, 20f);
        Absorb = Math.Clamp(file.GetFloat("water.absorb", Absorb), 0f, 100f);
        EdgeFade = Math.Clamp(file.GetFloat("water.edge_fade", EdgeFade), 0.001f, 1f);
        Reflection = file.GetFloat("water.reflection", Reflection ? 1f : 0f) >= 0.5f;
        ReflectionDivisor = (int)Math.Clamp(file.GetFloat("water.reflection_divisor", ReflectionDivisor), 1f, 4f);
        ReflectionLod = (int)Math.Clamp(file.GetFloat("water.reflection_lod", ReflectionLod), 0f, Mesh.MaxLevels - 1);
        Reflectivity = Math.Clamp(file.GetFloat("water.reflectivity", Reflectivity), 0f, 1f);
        ReflectionDistort = Math.Clamp(file.GetFloat("water.reflection_distort", ReflectionDistort), 0f, 20f);
    }
}
