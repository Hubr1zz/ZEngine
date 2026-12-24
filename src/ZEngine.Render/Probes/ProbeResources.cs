using System.Buffers.Binary;
using System.Runtime.InteropServices;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// GPU copy of a <see cref="ProbeVolume"/>, or the window of a streamed world (<see cref="ProbeWindow"/>), for scene group 0
/// (bindings 13, 14 and 16): <see cref="ProbeUniforms"/>, one 3D RGBA16Float texture with the L1 coefficients (c0, cx, cy,
/// cz), the louver-open grid, that of the sky and, when the louver matters, the louver-closed one behind each other along
/// z (one sampled texture of the shader stage instead of three; the shaders fetch single texels, so the seams never
/// filter), and one 3D RGBA8Unorm texture (AO, validity with the density level, secondary row / 255, row weight). Without
/// a grid zero textures of one probe are bound and the uniform says disabled.
/// </summary>
public sealed unsafe class ProbeResources : IDisposable
{
    public const WGPUTextureFormat ShFormat = WGPUTextureFormat.RGBA16Float;
    public const WGPUTextureFormat AuxFormat = WGPUTextureFormat.RGBA8Unorm;
    private const ulong Usage = WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopyDst;
    private const int ShBytes = ProbeVolume.Coefficients * 2;

    /// <summary>Probes over which the window of a streamed world fades out at its edge.</summary>
    private const float FadeProbes = 8f;

    private readonly GpuDevice _gpu;
    private readonly ProbeWindow? _window;

    /// <param name="isWritable">Lights that differ from the bake change the window (<see cref="StreamedProbes"/>), so it is kept as baked beside it.</param>
    public ProbeResources(GpuDevice gpu, ProbeWindow? window, bool isWritable = false)
    {
        _gpu = gpu;
        _window = window;
        UniformBuffer = gpu.CreateBuffer("probes", (ulong)sizeof(ProbeUniforms), WGPU.WGPUBufferUsage_Uniform);
        if (window == null)
        {
            Upload(null);
            return;
        }
        const int side = BoxWindow.Side * ProbeWindow.TileCells;
        const int height = BoxWindow.Levels * ProbeWindow.TileCells;
        var usage = Usage;
        if (isWritable)
        {
            usage |= WGPU.WGPUTextureUsage_StorageBinding | WGPU.WGPUTextureUsage_CopySrc;
            BakedSh = GpuTexture.Create3D(gpu, "probes.baked_sh", side, height, side * window.Layers, ShFormat, Usage);
            BakedAux = GpuTexture.Create3D(gpu, "probes.baked_aux", side, height, side, AuxFormat, Usage);
        }
        IsWritable = isWritable;
        Sh = GpuTexture.Create3D(gpu, "probes.sh", side, height, side * window.Layers, ShFormat, usage);
        Aux = GpuTexture.Create3D(gpu, "probes.aux", side, height, side * 2, AuxFormat, usage);
    }

    /// <summary>What the tiles of a writable window hold: <see cref="Sh"/>, and the first half of <see cref="Aux"/>.</summary>
    public GpuTexture? BakedSh { get; }

    public GpuTexture? BakedAux { get; }

    public WGPUBufferImpl* UniformBuffer { get; private set; }

    /// <summary>Louver open, then the sky, then louver closed if it matters.</summary>
    public GpuTexture Sh { get; private set; } = null!;

    /// <summary>The aux bytes, then the walls (<see cref="ProbeVolume.Walls"/>).</summary>
    public GpuTexture Aux { get; private set; } = null!;

    /// <summary>The uploaded grid, or null.</summary>
    public ProbeVolume? Volume { get; private set; }

    /// <summary>Increments whenever the textures are replaced (bind groups that hold them must be rebuilt).</summary>
    public int Generation { get; private set; }

    /// <summary>Compute shaders can write the textures (<see cref="RealtimeProbes"/>, <see cref="StreamedProbes"/>).</summary>
    public bool IsWritable { get; private set; }

    /// <summary>Replaces the textures with <paramref name="volume"/> (null = placeholders of one probe).</summary>
    public void Upload(ProbeVolume? volume, bool isWritable = false)
    {
        if (_window != null)
            throw new InvalidOperationException("the probes of a streamed world come in tiles");
        Sh?.Dispose();
        Aux?.Dispose();
        Volume = volume;
        Generation++;
        IsWritable = isWritable && volume != null;
        if (volume == null)
        {
            Sh = GpuTexture.Create3D(_gpu, "probes.sh", 1, 1, 1, ShFormat, Usage);
            Aux = GpuTexture.Create3D(_gpu, "probes.aux", 1, 1, 1, AuxFormat, Usage);
            Sh.Upload3D(_gpu, new byte[ShBytes], ShBytes);
            Aux.Upload3D(_gpu, new byte[ProbeVolume.AuxBytes], ProbeVolume.AuxBytes);
            return;
        }
        var usage = Usage;
        if (isWritable)
            usage |= WGPU.WGPUTextureUsage_StorageBinding;
        Sh = GpuTexture.Create3D(_gpu, "probes.sh", volume.DimX, volume.DimY, volume.DimZ * (volume.HasTwoStates ? 3 : 2), ShFormat, usage);
        Aux = GpuTexture.Create3D(_gpu, "probes.aux", volume.DimX, volume.DimY, volume.DimZ * 2, AuxFormat, usage);
        Sh.Upload3D(_gpu, [.. ToHalves(volume.ShOpen), .. ToHalves(volume.Sky), .. volume.HasTwoStates ? ToHalves(volume.ShClosed) : []], ShBytes);
        var aux = (byte[])volume.Aux.Clone();
        for (var index = 0; index < volume.Count; index++)
            aux[index * ProbeVolume.AuxBytes + 1] = Validity(volume, index);
        Aux.Upload3D(_gpu, [.. aux, .. MemoryMarshal.AsBytes(volume.Walls.AsSpan())], ProbeVolume.AuxBytes);
    }

    /// <summary>
    /// The validity byte of the texture: 0 inside geometry, else 255 less a number for debug.view = probe_levels (the shaders
    /// only ask whether it is above one half).
    /// </summary>
    public static byte Validity(bool isValid, int level, bool isBaked)
    {
        if (!isValid)
            return 0;
        return (byte)(byte.MaxValue - 2 * level - (isBaked ? 0 : 1));
    }

    public static byte Validity(ProbeVolume volume, int index) => Validity(volume.IsValid(index), volume.Bricks?.Level(index) ?? 0, volume.Bricks?.IsBaked(index) ?? true);

    /// <summary>Writes a tile to its place in the window.</summary>
    /// <param name="sh"><see cref="ProbeWindow.ShBytesPerTile"/> bytes.</param>
    /// <param name="aux">Aux bytes of its probes with <see cref="Validity"/>, then their walls: <see cref="ProbeWindow.AuxBytesPerTile"/> bytes.</param>
    public void WriteTile((int X, int Y, int Z) tile, ReadOnlySpan<byte> sh, ReadOnlySpan<byte> aux)
    {
        const int bytes = ProbeWindow.ProbesPerTile * ShBytes;
        const int auxBytes = ProbeWindow.AuxBytesPerTile / 2;
        var (x, y, z) = _window!.Texel(tile);
        for (var layer = 0; layer < _window.Layers; layer++)
        {
            var depth = z + layer * BoxWindow.Side * ProbeWindow.TileCells;
            Sh.UploadBox(_gpu, x, y, depth, sh.Slice(layer * bytes, bytes), ProbeWindow.TileCells, ShBytes);
            BakedSh?.UploadBox(_gpu, x, y, depth, sh.Slice(layer * bytes, bytes), ProbeWindow.TileCells, ShBytes);
        }
        BakedAux?.UploadBox(_gpu, x, y, z, aux[..auxBytes], ProbeWindow.TileCells, ProbeVolume.AuxBytes);
        Aux.UploadBox(_gpu, x, y, z, aux[..auxBytes], ProbeWindow.TileCells, ProbeVolume.AuxBytes);
        Aux.UploadBox(_gpu, x, y, z + BoxWindow.Side * ProbeWindow.TileCells, aux[auxBytes..], ProbeWindow.TileCells, ProbeVolume.WallBytes);
    }

    /// <summary>What the picture sees in a writable window (tests): the coefficients of the open grid and the aux bytes, by texel, x first.</summary>
    public (Half[] Sh, byte[] Aux) Read()
    {
        if (_window == null || !IsWritable)
            throw new InvalidOperationException("only the probes of a streamed world with probe.realtime = 1 can be read back");
        return (Read<Half>(Sh, ShBytes), Read<byte>(Aux, ProbeVolume.AuxBytes));
    }

    private T[] Read<T>(GpuTexture texture, int texelBytes) where T : unmanaged
    {
        const uint side = BoxWindow.Side * ProbeWindow.TileCells;
        const uint height = BoxWindow.Levels * ProbeWindow.TileCells;
        var bytes = (nuint)(side * height * side * (uint)texelBytes);
        var buffer = _gpu.CreateBuffer("probes.read", bytes, WGPU.WGPUBufferUsage_MapRead);
        try
        {
            var encoder = WGPU.DeviceCreateCommandEncoder(_gpu.Device, null);
            var source = new WGPUTexelCopyTextureInfo { texture = texture.Texture, aspect = WGPUTextureAspect.All };
            var destination = new WGPUTexelCopyBufferInfo { buffer = buffer, layout = new WGPUTexelCopyBufferLayout { bytesPerRow = side * (uint)texelBytes, rowsPerImage = height } };
            var extent = new WGPUExtent3D { width = side, height = height, depthOrArrayLayers = side };
            WGPU.CommandEncoderCopyTextureToBuffer(encoder, &source, &destination, &extent);
            var commands = WGPU.CommandEncoderFinish(encoder, null);
            WGPU.CommandEncoderRelease(encoder);
            WGPU.QueueSubmit(_gpu.Queue, 1, &commands);
            WGPU.CommandBufferRelease(commands);
            if (!WgpuUtil.MapReadSync(_gpu.Instance, _gpu.Device, buffer, 0, bytes, out var message))
                throw new InvalidOperationException($"probe map failed: {message}");
            var values = new ReadOnlySpan<T>(WGPU.BufferGetConstMappedRange(buffer, 0, bytes), (int)bytes / sizeof(T)).ToArray();
            WGPU.BufferUnmap(buffer);
            return values;
        }
        finally
        {
            WGPU.BufferRelease(buffer);
        }
    }

    /// <summary>Largest magnitude written to the half-float textures (half max is 65504).</summary>
    public const float MaxHalf = 65000f;

    /// <summary>Little-endian halves of <paramref name="values"/>, clamped to ±<see cref="MaxHalf"/> (NaN becomes 0).</summary>
    public static byte[] ToHalves(ReadOnlySpan<float> values)
    {
        var bytes = new byte[values.Length * 2];
        ToHalves(values, bytes);
        return bytes;
    }

    /// <summary>The same into <paramref name="bytes"/>.</summary>
    public static void ToHalves(ReadOnlySpan<float> values, Span<byte> bytes)
    {
        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i];
            if (float.IsNaN(value))
                value = 0f;
            BinaryPrimitives.WriteHalfLittleEndian(bytes[(i * 2)..], (Half)Math.Clamp(value, -MaxHalf, MaxHalf));
        }
    }

    /// <summary>A baked grid lights the scene; without one (or with probe.enabled = 0) only light.ambient does.</summary>
    public bool IsUsed(RenderSettings settings) => settings.ProbeEnabled && (_window != null || Volume != null);

    /// <summary>How the picture mixes the grids since <see cref="WriteUniforms"/>: share of the closed one, radiance of the sky.</summary>
    public float ClosedShare { get; private set; }

    public float SkyRadiance { get; private set; }

    /// <summary>The closed grid of a window differs from the open one, by the sun.</summary>
    public bool HasTwoStates => _window is { HasTwoStates: true };

    /// <summary>Writes this frame's probe uniform (runtime probe.* values; disabled without a grid or with probe.enabled = 0).</summary>
    /// <param name="skyRadiance">Radiance of the sky now; that of the settings is the one the bake was made for.</param>
    /// <param name="sun">Strength of the main light now, 1 = as baked.</param>
    public void WriteUniforms(RenderSettings settings, float skyRadiance, float sun)
    {
        var louver = settings.MainCookie ? Math.Clamp(settings.PaletteBlend, 0f, 1f) : 0f;
        (ClosedShare, SkyRadiance) = (louver + (1f - louver) * (1f - sun), skyRadiance);
        var uniforms = new ProbeUniforms { Spacing = 1f, ClosedShare = ClosedShare, SkyRadiance = skyRadiance, Intensity = settings.ProbeIntensity, NormalBias = settings.ProbeNormalBias, AoStrength = settings.ProbeAoStrength };
        if (settings.ProbeEnabled && _window != null)
            Place(ref uniforms, _window);
        else if (settings.ProbeEnabled && Volume != null)
            Place(ref uniforms, Volume);
        _gpu.Write(UniformBuffer, uniforms);
    }

    private static void Place(ref ProbeUniforms uniforms, ProbeVolume volume)
    {
        uniforms.Enabled = 1;
        uniforms.Origin = volume.Origin;
        uniforms.Spacing = volume.Spacing;
        (uniforms.HighX, uniforms.HighY, uniforms.HighZ) = (volume.DimX - 1, volume.DimY - 1, volume.DimZ - 1);
        uniforms.WrapX = uniforms.WrapY = uniforms.WrapZ = -1;
        uniforms.SkyOffset = volume.DimZ;
        uniforms.ClosedOffset = volume.HasTwoStates ? 2 * volume.DimZ : 0;
    }

    private static void Place(ref ProbeUniforms uniforms, ProbeWindow window)
    {
        const int side = BoxWindow.Side * ProbeWindow.TileCells;
        uniforms.Enabled = 1;
        uniforms.Spacing = window.Spacing;
        var (low, high) = (window.MinTile, window.MaxTile);
        (uniforms.LowX, uniforms.LowY, uniforms.LowZ) = (low.X * ProbeWindow.TileCells, low.Y * ProbeWindow.TileCells, low.Z * ProbeWindow.TileCells);
        (uniforms.HighX, uniforms.HighY, uniforms.HighZ) = (high.X * ProbeWindow.TileCells - 1, high.Y * ProbeWindow.TileCells - 1, high.Z * ProbeWindow.TileCells - 1);
        (uniforms.WrapX, uniforms.WrapY, uniforms.WrapZ) = (side - 1, BoxWindow.Levels * ProbeWindow.TileCells - 1, side - 1);
        uniforms.Fade = 1f / FadeProbes;
        uniforms.SkyOffset = side;
        uniforms.ClosedOffset = window.HasTwoStates ? 2 * side : 0;
    }

    public void Dispose()
    {
        Sh?.Dispose();
        Aux?.Dispose();
        BakedSh?.Dispose();
        BakedAux?.Dispose();
        if (UniformBuffer != null)
            WGPU.BufferRelease(UniformBuffer);
        UniformBuffer = null;
    }
}
