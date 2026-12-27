using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>Levels of detail of the mesh instances (params lod.*, docs/植被分档与风.md). Sizes are shares of the screen height, about the diameter of the model on screen.</summary>
public sealed record MeshLodSettings
{
    /// <summary>Smallest ratio between two thresholds in a row, so that at most two levels are drawn at once.</summary>
    private const float SwitchRatio = 0.8f;

    /// <summary>lod.enabled: 0 = every model with its finest level at any distance.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>lod.switch: below the first size level 1 takes over, below the second level 2, below the third level 3.</summary>
    public Vector3 Switch { get; init; } = new(0.28f, 0.09f, 0.03f);

    /// <summary>lod.fade: how far (relative) around a switch both levels are drawn, sharing the pixels; 0 = switch at once.</summary>
    public float Fade { get; init; } = 0.05f;

    /// <summary>lod.cull: smaller models are not drawn (only models with several levels).</summary>
    public float Cull { get; init; } = 0.004f;

    /// <summary>lod.shadow_bias: how many levels coarser than the picture the shadow is in the cascades after the first; from 1 on, the enlarged leaves of the coarser level can throw dark spots on the drawn ones.</summary>
    public int ShadowBias { get; init; }

    /// <summary>lod.shadow_cull: smaller models cast no shadow (only models with several levels).</summary>
    public float ShadowCull { get; init; } = 0.02f;

    /// <summary>lod.force: draw every model with this level (its last one if it has fewer), to look at it; -1 = by size.</summary>
    public int Force { get; init; } = -1;

    /// <summary>Whether two levels are blended around a switch.</summary>
    public bool IsFading => Enabled && Force < 0 && Fade > 0f;

    public MeshLodSettings With(ParamFile file)
    {
        var limits = file.GetVec3("lod.switch", Switch);
        if (!float.IsFinite(limits.X + limits.Y + limits.Z))
            limits = Switch;
        limits.X = Math.Clamp(limits.X, 0f, 10f);
        limits.Y = Math.Clamp(limits.Y, 0f, limits.X * SwitchRatio);
        limits.Z = Math.Clamp(limits.Z, 0f, limits.Y * SwitchRatio);
        return new MeshLodSettings
        {
            Enabled = Number(file, "lod.enabled", Enabled ? 1f : 0f, 0f, 1f) >= 0.5f,
            Switch = limits,
            Fade = Number(file, "lod.fade", Fade, 0f, 0.1f),
            Cull = Number(file, "lod.cull", Cull, 0f, 1f),
            ShadowBias = (int)MathF.Round(Number(file, "lod.shadow_bias", ShadowBias, 0f, Mesh.MaxLevels - 1)),
            ShadowCull = Number(file, "lod.shadow_cull", ShadowCull, 0f, 1f),
            Force = (int)MathF.Round(Number(file, "lod.force", Force, -1f, Mesh.MaxLevels - 1)),
        };
    }

    private static float Number(ParamFile file, string key, float fallback, float min, float max)
    {
        var value = file.GetFloat(key, fallback);
        return float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
    }
}

/// <summary>WGSL <c>MeshLod</c> uniform (64 bytes) of mesh_lod.wgsl.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct MeshLodUniforms
{
    /// <summary><see cref="Forced"/> when the size decides.</summary>
    public const uint Free = 0xFFFFFFFF;

    public Vector3 Camera;
    public float Scale;
    public Vector4 Switches;
    public float Fade;
    public float Cull;
    public float ShadowCull;
    public uint ShadowBias;
    public uint Cascades;
    public uint Forced;
    public uint Pad0;
    public uint Pad1;

    /// <param name="cascades">Cull views 1..cascades are cascades of the main light.</param>
    public static MeshLodUniforms From(MeshLodSettings settings, Vector3 camera, float fovDegrees, int cascades)
    {
        var forced = Free;
        if (!settings.Enabled)
            forced = 0;
        else if (settings.Force >= 0)
            forced = (uint)settings.Force;
        return new MeshLodUniforms
        {
            Camera = camera,
            Scale = 1f / MathF.Tan(fovDegrees * MathUtil.DegToRad * 0.5f),
            Switches = new Vector4(settings.Switch, 0f),
            Fade = settings.Fade,
            Cull = settings.Cull,
            ShadowCull = settings.ShadowCull,
            ShadowBias = (uint)settings.ShadowBias,
            Cascades = (uint)cascades,
            Forced = forced,
        };
    }
}

/// <summary>CPU reference of mesh_lod.wgsl, and the place of the level in the slot flags (bits 2-3 the level, 4-5 the last level of the instance).</summary>
public static class MeshLodMath
{
    public static uint Flags(int level, int last) => (uint)level << 2 | (uint)last << 4;

    public static int LevelOf(uint flags) => (int)(flags >> 2 & 3);

    public static int LastOf(uint flags) => (int)(flags >> 4 & 3);

    /// <summary>About the share of the screen height the sphere covers.</summary>
    public static float Size(in MeshLodUniforms lod, Vector4 sphere) => sphere.W * lod.Scale / MathF.Max(Vector3.Distance(new Vector3(sphere.X, sphere.Y, sphere.Z), lod.Camera), 1e-4f);

    public static int Level(in MeshLodUniforms lod, float size, int last)
    {
        var level = 0;
        for (var k = 0; k < 3; k++)
        {
            if (size < lod.Switches[k])
                level++;
        }
        return Math.Min(level, last);
    }

    /// <summary>Whether cull view <paramref name="view"/> draws the slot; <paramref name="margin"/> = relative closeness of its size to a threshold.</summary>
    public static bool Selected(in MeshLodUniforms lod, int view, uint flags, Vector4 sphere, out float margin)
    {
        margin = float.MaxValue;
        var last = LastOf(flags);
        if (last == 0)
            return true;
        var level = LevelOf(flags);
        if (lod.Forced != MeshLodUniforms.Free)
            return level == Math.Min((int)lod.Forced, last);
        var size = Size(lod, sphere);
        var fade = view == 0 ? lod.Fade : 0f;
        var smallest = view == 0 ? lod.Cull : lod.ShadowCull;
        margin = Closeness(size, smallest);
        for (var k = 0; k < 3; k++)
            margin = MathF.Min(margin, MathF.Min(Closeness(size * (1f + fade), lod.Switches[k]), Closeness(size * (1f - fade), lod.Switches[k])));
        if (size < smallest)
            return false;
        if (view == 0)
            return level >= Level(lod, size * (1f + fade), last) && level <= Level(lod, size * (1f - fade), last);
        var wanted = Level(lod, size, last);
        if (view > 1 && view <= lod.Cascades)
            wanted = Math.Min(wanted + (int)lod.ShadowBias, last);
        return level == wanted;
    }

    /// <summary>The noise values, from X up to Y, at which a pixel belongs to the slot's level (lod_pixels of mesh_lod.wgsl).</summary>
    public static Vector2 Pixels(in MeshLodUniforms lod, uint flags, Vector4 sphere)
    {
        var last = LastOf(flags);
        if (last == 0 || lod.Forced != MeshLodUniforms.Free)
            return new Vector2(0f, 1f);
        var level = LevelOf(flags);
        return new Vector2(level < last ? Coarser(lod, level, sphere) : 0f, level > 0 ? Coarser(lod, level - 1, sphere) : 1f);
    }

    // Share of the pixels that the coarser level of switch k has.
    private static float Coarser(in MeshLodUniforms lod, int k, Vector4 sphere) => Math.Clamp((lod.Switches[k] / MathF.Max(Size(lod, sphere), 1e-6f) - (1f - lod.Fade)) / MathF.Max(2f * lod.Fade, 1e-6f), 0f, 1f);

    private static float Closeness(float size, float limit) => MathF.Abs(size - limit) / MathF.Max(limit, 1e-6f);
}
