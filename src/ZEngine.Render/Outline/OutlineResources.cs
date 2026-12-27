using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.Core;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>WGSL <c>OutlineStyle</c> (outline.wgsl, 48 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuOutlineStyle
{
    /// <summary>Linear.</summary>
    public Vector3 ColorMin;
    public float Strength;

    /// <summary>Linear.</summary>
    public Vector3 ColorMax;
    public float Threshold;
    public float ThresholdFull;
    public float FadeNear;
    public float FadeFar;
    public float FadeCurve;

    public static GpuOutlineStyle From(OutlineStyle style) => new()
    {
        ColorMin = OkLab.SrgbToLinear(style.ColorMin),
        Strength = style.Strength,
        ColorMax = OkLab.SrgbToLinear(style.ColorMax),
        Threshold = style.Threshold,
        ThresholdFull = style.ThresholdFull,
        FadeNear = style.FadeNear,
        FadeFar = style.FadeFar,
        FadeCurve = style.FadeCurve,
    };
}

/// <summary>WGSL <c>Outline</c> (outline.wgsl, 144 bytes, uniform).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct OutlineUniforms
{
    public GpuOutlineStyle Building;
    public GpuOutlineStyle Foliage;
    public GpuOutlineStyle Decor;
}

/// <summary>Uniform buffer of <see cref="OutlineSettings"/>, read by <see cref="FogApplyPass"/>.</summary>
public sealed unsafe class OutlineResources(GpuDevice gpu) : IDisposable
{
    public WGPUBufferImpl* UniformBuffer { get; private set; } = gpu.CreateBuffer("outline.uniforms", (ulong)sizeof(OutlineUniforms), WGPU.WGPUBufferUsage_Uniform | WGPU.WGPUBufferUsage_CopyDst);

    public void Upload(OutlineSettings settings) => gpu.Write(UniformBuffer, new OutlineUniforms { Building = GpuOutlineStyle.From(settings.Building), Foliage = GpuOutlineStyle.From(settings.Foliage), Decor = GpuOutlineStyle.From(settings.Decor) });

    public void Dispose()
    {
        if (UniformBuffer != null)
            WGPU.BufferRelease(UniformBuffer);
        UniformBuffer = null;
    }
}
