using System.Text;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>One G-buffer texture: graph resource name, format, how the lighting pass binds and declares it.</summary>
public readonly record struct GBufferChannel(string Name, WGPUTextureFormat Format, WGPUTextureSampleType SampleType, string WgslType, string Meaning, bool WrittenByGeometry = true)
{
    /// <summary>WGSL variable name: resource name with '.' replaced by '_'.</summary>
    public string WgslName => Name.Replace('.', '_');
}

/// <summary>
/// The single table describing the G-buffer. Adding or removing a channel means editing this table and the geometry
/// shader outputs (color target i = <see cref="GeometryColors"/>[i]); the lighting pass binds and declares every entry
/// from here. Channels with <see cref="GBufferChannel.WrittenByGeometry"/> = false are written by a later pass (Decal).
/// </summary>
public sealed class GBufferLayout
{
    public GBufferLayout(IReadOnlyList<GBufferChannel> colors, GBufferChannel depth)
    {
        Colors = colors;
        Depth = depth;
    }

    /// <summary>Material model D21 layout.</summary>
    public static GBufferLayout Default { get; } = new(
        [
            new("gbuffer.material", WGPUTextureFormat.RGBA16Uint, WGPUTextureSampleType.Uint, "texture_2d<u32>",
                "r=primary palette row 0..255, g=secondary row 0..255, b=secondary row weight 0..255, high bytes of rgb=pen strokes, coverage, needed density and middle of the group (hatch.wgsl) or, with brush_light, the brush axis in rg, or on cards and grass with transmission the side seen in rg (common.wgsl), a=material index (bits 0..14) | emissive flag (bit 15)"),
            new("gbuffer.albedo", WGPUTextureFormat.RGBA8Unorm, WGPUTextureSampleType.UnfilterableFloat, "texture_2d<f32>",
                "rgb=texture color (glTF baseColorFactor x vertex color x baseColor texture), a=per-pixel t mask (1; effective t = a x material t), brush relief with brush_light, thinness with transmission (transmission.wgsl)"),
            new("gbuffer.normal", WGPUTextureFormat.RGBA16Float, WGPUTextureSampleType.UnfilterableFloat, "texture_2d<f32>",
                "xyz=world normal (TBN x normal map, normalTexture.scale applied), w=AO (occlusion texture R, strength applied)"),
            new("gbuffer.motion", WGPUTextureFormat.RG16Float, WGPUTextureSampleType.UnfilterableFloat, "texture_2d<f32>",
                "rg=motion uv_now - uv_prev (screen uv, unjittered current and previous view-projection; read by Taa)"),
            new("gbuffer.decal", WGPUTextureFormat.RGBA8Unorm, WGPUTextureSampleType.UnfilterableFloat, "texture_2d<f32>",
                "rgb=weights of the decal secondary rows decal.row_r/g/b, a=darkening (soot, wet stains); cleared and max-blended by Decal",
                false),
        ],
        new GBufferChannel("depth", WGPUTextureFormat.Depth32Float, WGPUTextureSampleType.Depth, "texture_depth_2d", "hardware depth"));

    public IReadOnlyList<GBufferChannel> Colors { get; }

    /// <summary>Color channels the geometry pass renders (its MRT, color target i = entry i; kept within 32 bytes per sample).</summary>
    public IEnumerable<GBufferChannel> GeometryColors => Colors.Where(channel => channel.WrittenByGeometry);

    public GBufferChannel Depth { get; }

    /// <summary>Colors followed by depth, in binding order.</summary>
    public IEnumerable<GBufferChannel> All => Colors.Append(Depth);

    /// <summary>WGSL declarations for all channels in <paramref name="group"/>, binding = table order.</summary>
    public string WgslBindings(int group)
    {
        var text = new StringBuilder();
        text.AppendLine("// ---- generated from GBufferLayout (do not edit here) ----");
        var binding = 0;
        foreach (var channel in All)
        {
            text.AppendLine($"// {channel.Name}: {channel.Format}, {channel.Meaning}");
            text.AppendLine($"@group({group}) @binding({binding}) var {channel.WgslName}: {channel.WgslType};");
            binding++;
        }
        text.AppendLine("// ---- end generated ----");
        return text.ToString();
    }
}
