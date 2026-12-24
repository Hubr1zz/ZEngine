using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>WGSL <c>Ao</c> (ao_common.wgsl, 112 bytes, uniform): D22 small-radius AO and capsule occlusion parameters, and the contact shadow parameters.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct AoUniforms
{
    /// <summary>World → view (right-handed, camera looks down −Z); the GTAO pass flips Z to XeGTAO's +Z-forward convention.</summary>
    public Matrix4x4 View;
    /// <summary>ao.radius in meters.</summary>
    public float Radius;
    /// <summary>ao.strength (0 = small AO off: the pass is skipped and lighting uses 1).</summary>
    public float Strength;
    /// <summary>ao.direct.</summary>
    public float Direct;
    /// <summary>ao.capsule.strength, 0 when ao.capsule.enabled = 0.</summary>
    public float CapsuleStrength;
    public uint Slices;
    public uint Steps;
    public uint CapsuleCount;
    /// <summary>View-space size of one pixel at view depth 1: 2 tan(fov / 2) / viewport height.</summary>
    public float PixelScale;
    /// <summary>Capsule groups (<see cref="AoMath.BuildGroups"/>).</summary>
    public uint GroupCount;
    /// <summary>shadow.contact.length in meters.</summary>
    public float ContactLength;
    /// <summary>shadow.contact.steps, 0 when shadow.contact.enabled = 0 (contact pass skipped, <see cref="SsaoPass"/> writes 1 to the G channel).</summary>
    public uint ContactSteps;
    /// <summary>Assumed occluder thickness in meters (<see cref="ContactShadowMath.Thickness"/>).</summary>
    public float ContactThickness;
}

/// <summary>WGSL <c>CapsuleGroup</c> (32 bytes, storage): bounding sphere and capsule range of a <see cref="CapsuleGroup"/>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuCapsuleGroup
{
    public Vector3 Center;
    public float Radius;
    public uint First;
    public uint Count;
    public uint Pad0;
    public uint Pad1;
}

/// <summary>WGSL <c>Capsule</c> (32 bytes, storage): segment a–b and radius.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuCapsule
{
    public Vector3 A;
    public float Radius;
    public Vector3 B;
    public float Pad0;
}

/// <summary>
/// GPU state of the D22 AO: the <see cref="AoUniforms"/> buffer, the capsule storage buffer and the capsule group buffer,
/// refilled every frame from <see cref="SetCapsules"/> (the creatures visible this frame). The buffers grow by doubling up
/// to <see cref="MaxCapsules"/>; capsules beyond it are dropped with a log line. The lighting pass loops over all groups
/// per pixel and over the capsules of the groups (<see cref="AoMath.BuildGroups"/>: runs of one creature's chain) whose
/// bounding sphere contains the
/// pixel; no screen tile culling yet (D22 "间接阴影" asks for it; see 架构地图).
/// </summary>
public sealed unsafe class AoResources : IDisposable
{
    public const int MaxCapsules = 4096;
    private const int InitialCapacity = 64;

    private readonly GpuDevice _gpu;
    private readonly List<OccluderCapsule> _capsules = [];
    private GpuCapsule[] _staging = new GpuCapsule[InitialCapacity];
    private GpuCapsuleGroup[] _groups = new GpuCapsuleGroup[InitialCapacity];
    private readonly List<CapsuleGroup> _groupList = [];
    private bool _warnedOverflow;

    public AoResources(GpuDevice gpu)
    {
        _gpu = gpu;
        UniformBuffer = gpu.CreateBuffer("ao.uniforms", (ulong)sizeof(AoUniforms), WGPU.WGPUBufferUsage_Uniform | WGPU.WGPUBufferUsage_CopyDst);
        CapsuleCapacity = InitialCapacity;
        CapsuleBuffer = gpu.CreateBuffer("ao.capsules", CapsuleBufferSize, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopyDst);
        GroupBuffer = gpu.CreateBuffer("ao.capsule_groups", GroupBufferSize, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopyDst);
        // ao.small holds two channels (R small AO, G contact shadow). RG8 and R8 need texture-formats-tier1 for storage
        // writes; without it RGBA8Unorm (core storage format, same 8-bit values, two unused channels) and R32Float.
        Format = gpu.HasTier1Formats ? WGPUTextureFormat.RG8Unorm : WGPUTextureFormat.RGBA8Unorm;
        ContactFormat = gpu.HasTier1Formats ? WGPUTextureFormat.R8Unorm : WGPUTextureFormat.R32Float;
    }

    /// <summary>Format of the small AO texture (graph resource <see cref="SsaoPass.Output"/>): R = small AO, G = contact shadow visibility.</summary>
    public WGPUTextureFormat Format { get; }

    /// <summary>WGSL storage texel format matching <see cref="Format"/>.</summary>
    public string WgslFormat => Format == WGPUTextureFormat.RG8Unorm ? "rg8unorm" : "rgba8unorm";

    /// <summary>Format of the contact shadow march result (graph resource <see cref="ContactShadowPass.Output"/>), one channel.</summary>
    public WGPUTextureFormat ContactFormat { get; }

    /// <summary>WGSL storage texel format matching <see cref="ContactFormat"/>.</summary>
    public string ContactWgslFormat => ContactFormat == WGPUTextureFormat.R8Unorm ? "r8unorm" : "r32float";

    public WGPUBufferImpl* UniformBuffer { get; private set; }

    public WGPUBufferImpl* CapsuleBuffer { get; private set; }

    public int CapsuleCapacity { get; private set; }

    public ulong CapsuleBufferSize => (ulong)(CapsuleCapacity * sizeof(GpuCapsule));

    /// <summary>The capsule groups (at most one per capsule).</summary>
    public WGPUBufferImpl* GroupBuffer { get; private set; }

    public ulong GroupBufferSize => (ulong)(CapsuleCapacity * sizeof(GpuCapsuleGroup));

    /// <summary>Changes whenever <see cref="CapsuleBuffer"/> is replaced (bind groups that use it rebuild).</summary>
    public int Generation { get; private set; }

    /// <summary>Capsules uploaded for the current frame.</summary>
    public IReadOnlyList<OccluderCapsule> Capsules => _capsules;

    /// <summary>False when ao.strength = 0 this frame (the small AO pass computes no GTAO; it still runs while <see cref="ContactActive"/>).</summary>
    public bool SmallActive { get; private set; }

    /// <summary>False when shadow.contact.enabled = 0 this frame (the contact shadow pass does nothing).</summary>
    public bool ContactActive { get; private set; }

    /// <summary>Replaces the occluder list (taken over from the next <see cref="Upload"/>).</summary>
    public void SetCapsules(ReadOnlySpan<OccluderCapsule> capsules)
    {
        _capsules.Clear();
        foreach (var capsule in capsules)
            _capsules.Add(capsule);
    }

    /// <summary>Writes the uniforms and the capsule list for this frame.</summary>
    public void Upload(RenderSettings settings, Matrix4x4 view, int viewportHeight, TextWriter log)
    {
        var count = Math.Min(_capsules.Count, MaxCapsules);
        if (_capsules.Count > MaxCapsules && !_warnedOverflow)
        {
            log.WriteLine($"ao: {_capsules.Count} occluder capsules, only the first {MaxCapsules} are used");
            _warnedOverflow = true;
        }
        if (!settings.AoCapsuleEnabled || settings.AoCapsuleStrength <= 0f)
            count = 0;
        if (count > CapsuleCapacity)
            Grow(count);
        if (_staging.Length < count)
            _staging = new GpuCapsule[CapsuleCapacity];
        for (var i = 0; i < count; i++)
        {
            var capsule = _capsules[i];
            _staging[i] = new GpuCapsule { A = capsule.A, Radius = capsule.Radius, B = capsule.B };
        }
        _groupList.Clear();
        AoMath.BuildGroups(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_capsules)[..count], _groupList);
        var groupCount = _groupList.Count;
        if (_groups.Length < groupCount)
            _groups = new GpuCapsuleGroup[CapsuleCapacity];
        for (var g = 0; g < groupCount; g++)
        {
            var group = _groupList[g];
            _groups[g] = new GpuCapsuleGroup { Center = group.Center, Radius = group.Radius, First = (uint)group.First, Count = (uint)group.Count };
        }
        if (count > 0)
        {
            _gpu.Write<GpuCapsule>(CapsuleBuffer, 0, _staging.AsSpan(0, count));
            _gpu.Write<GpuCapsuleGroup>(GroupBuffer, 0, _groups.AsSpan(0, groupCount));
        }
        var (slices, steps) = AoMath.SliceSteps(settings.AoSamples);
        SmallActive = settings.AoStrength > 0f;
        ContactActive = settings.ContactShadowEnabled;
        var uniforms = new AoUniforms
        {
            View = view,
            Radius = settings.AoRadius,
            Strength = SmallActive ? settings.AoStrength : 0f,
            Direct = settings.AoDirect,
            CapsuleStrength = count > 0 ? settings.AoCapsuleStrength : 0f,
            Slices = (uint)slices,
            Steps = (uint)steps,
            CapsuleCount = (uint)count,
            GroupCount = (uint)groupCount,
            ContactLength = settings.ContactShadowLength,
            ContactSteps = ContactActive ? (uint)settings.ContactShadowSteps : 0u,
            ContactThickness = ContactShadowMath.Thickness(settings.ContactShadowLength),
            PixelScale = 2f * MathF.Tan(settings.FovDegrees * Core.MathUtil.DegToRad * 0.5f) / Math.Max(viewportHeight, 1),
        };
        _gpu.Write(UniformBuffer, uniforms);
    }

    private void Grow(int count)
    {
        var capacity = CapsuleCapacity;
        while (capacity < count)
            capacity *= 2;
        CapsuleCapacity = Math.Min(capacity, MaxCapsules);
        WGPU.BufferRelease(CapsuleBuffer);
        CapsuleBuffer = _gpu.CreateBuffer("ao.capsules", CapsuleBufferSize, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopyDst);
        WGPU.BufferRelease(GroupBuffer);
        GroupBuffer = _gpu.CreateBuffer("ao.capsule_groups", GroupBufferSize, WGPU.WGPUBufferUsage_Storage | WGPU.WGPUBufferUsage_CopyDst);
        _staging = new GpuCapsule[CapsuleCapacity];
        _groups = new GpuCapsuleGroup[CapsuleCapacity];
        Generation++;
    }

    public void Dispose()
    {
        if (CapsuleBuffer != null)
            WGPU.BufferRelease(CapsuleBuffer);
        if (GroupBuffer != null)
            WGPU.BufferRelease(GroupBuffer);
        GroupBuffer = null;
        if (UniformBuffer != null)
            WGPU.BufferRelease(UniformBuffer);
        CapsuleBuffer = null;
        UniformBuffer = null;
    }
}
