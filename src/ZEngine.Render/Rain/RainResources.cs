using System.Numerics;
using System.Runtime.InteropServices;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>WGSL <c>Rain</c> (rain_map.wgsl, 176 bytes, uniform): rain map placement, weather state, look parameters and the placement of a streamed world's rain map.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct RainUniforms
{
    public Vector2 Origin;
    public float Cell;
    /// <summary>0 = rain wetness off: every rain term is 0 and lighting matches the scene without rain.* keys.</summary>
    public uint Enabled;
    public uint Width;
    public uint Height;
    public Vector2 Tilt;
    /// <summary>Weather: x rain, y surface, z puddle, w seconds since the rain stopped.</summary>
    public Vector4 State;
    /// <summary>x rain.wall, y rain.streaks, z rain.puddle_noise, w rain.puddle_noise_scale.</summary>
    public Vector4 Surface;
    /// <summary>x rain.puddle_darken, y drop density, z drop radius, w rain.drop_slide.</summary>
    public Vector4 Look;
    /// <summary>x, y = moisture field range lo..hi of the standing dampness, z = rain.moisture_dry, w = rain.moisture_wet strength.</summary>
    public Vector4 Moisture;
    /// <summary>Lowest covered cell of the near layer (xy) and of the far one (zw), counted from the world origin (<see cref="RainWindow"/>).</summary>
    public int NearX;
    public int NearZ;
    public int FarX;
    public int FarZ;
    /// <summary>Usable tiles (<see cref="RainWindow.Complete"/>, <see cref="RainWindow.Loaded"/>).</summary>
    public ulong NearTiles;
    public ulong FarTiles;
    /// <summary>x = cells of the near layer along a cell of the far one, 0 = one map of a whole scene.</summary>
    public Vector4 Window;
    /// <summary>x = light and dark sides of a ripple, y = strength of those on wet ground, z = their radius (m).</summary>
    public Vector4 Ripples;
    /// <summary>x = rain.water, y = share of the storm (<see cref="RainSettings.StormShare"/>).</summary>
    public Vector4 Water;
}

/// <summary>
/// GPU side of the rain wetness (docs/雨淋潮湿.md): the rain map texture (RG32Float: top height, puddle potential; one
/// layer for a whole scene, the two layers of <see cref="RainWindow"/> for a streamed world, a 1x1 open-sky placeholder without rain) and the <see cref="RainUniforms"/> buffer, bound in Lighting's group 2. The uniforms
/// also place the scene's moisture field (<see cref="MoistureData"/>), which rain.wgsl reads for the standing dampness and
/// the drying speed.
/// </summary>
public sealed unsafe class RainResources : IDisposable
{
    private readonly GpuDevice _gpu;
    private readonly RainMap? _map;
    private readonly RainWindow? _window;

    public RainResources(GpuDevice gpu, RainMap? map, RainWindow? window = null)
    {
        _gpu = gpu;
        _map = map;
        _window = window;
        var width = map?.Width ?? 1;
        var height = map?.Height ?? 1;
        var usage = WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopyDst;
        if (window != null)
        {
            Texture = new GpuTexture(gpu, "rain_map", RainWindow.Cells, RainWindow.Cells, WGPUTextureFormat.RG32Float, usage, RainWindow.Layers, isArray: true);
        }
        else
        {
            Texture = new GpuTexture(gpu, "rain_map", width, height, WGPUTextureFormat.RG32Float, usage, isArray: true);
            float[] texels = map?.Texels() ?? [RainMap.Empty, 0f];
            Texture.Upload(gpu, 0, 0, MemoryMarshal.AsBytes(texels.AsSpan()), width, height, 8);
        }
        UniformBuffer = gpu.CreateBuffer("rain.uniforms", (ulong)sizeof(RainUniforms), WGPU.WGPUBufferUsage_Uniform | WGPU.WGPUBufferUsage_CopyDst);
        Upload(new RainSettings(), RainState.Dry);
    }

    public GpuTexture Texture { get; }

    public WGPUBufferImpl* UniformBuffer { get; }

    /// <summary>Writes a tile (height, potential pairs, x fastest) to its place in the texture of a streamed world.</summary>
    public void WriteTile(int layer, int x, int z, ReadOnlySpan<byte> texels) => Texture.UploadRegion(_gpu, layer, RainWindow.Texel(x), RainWindow.Texel(z), texels, RainWindow.TileCells, RainWindow.TileCells, 8);

    /// <summary>The scene's rain map, or null (no rain.enabled, or a streamed world).</summary>
    public RainMap? Map => _map;

    /// <summary>The scene knows where rain falls; without a map everything would count as open.</summary>
    public bool HasMap => _map != null || _window != null;

    /// <summary>Whether drops make rings on the water in the next frame.</summary>
    public bool FallsOnWater { get; private set; }

    /// <summary>Writes the uniforms of the next frame.</summary>
    public void Upload(RainSettings settings, RainState state)
    {
        FallsOnWater = HasMap && settings.Enabled && state.Rain > 0f && settings.Water > 0f;
        var uniforms = new RainUniforms
        {
            Enabled = HasMap && settings.Enabled ? 1u : 0u,
            Origin = _map?.Origin ?? Vector2.Zero,
            Cell = _map?.Cell ?? 1f,
            Width = (uint)(_map?.Width ?? 1),
            Height = (uint)(_map?.Height ?? 1),
            Tilt = _map?.Tilt ?? Vector2.Zero,
            State = new Vector4(state.Rain, state.Surface, state.Puddle, state.DrySeconds),
            Surface = new Vector4(settings.Wall, settings.Streaks, settings.PuddleNoise, settings.PuddleNoiseScale),
            Look = new Vector4(settings.PuddleDarken, settings.DropDensity, settings.DropRadius, settings.DropSlide),
            Ripples = new Vector4(settings.RippleLight, settings.RippleDamp, settings.RippleRadius, 0f),
            Moisture = new Vector4(settings.MoistureWetLow, settings.MoistureWetHigh, settings.MoistureDry, settings.MoistureWet),
            Water = new Vector4(settings.Water, settings.StormShare(state.Rain), 0f, 0f),
        };
        if (_window != null)
        {
            uniforms.Cell = _window.Cell;
            uniforms.Tilt = _window.Tilt;
            (uniforms.NearX, uniforms.NearZ) = FirstCell(0);
            (uniforms.FarX, uniforms.FarZ) = FirstCell(RainWindow.FarLayer);
            uniforms.NearTiles = _window.Complete(0);
            uniforms.FarTiles = _window.Loaded(RainWindow.FarLayer);
            uniforms.Window = new Vector4(RainWindow.FarScale, 0f, 0f, 0f);
        }
        _gpu.Write(UniformBuffer, uniforms);
    }

    private (int X, int Z) FirstCell(int layer)
    {
        var (x, z) = _window!.First(layer);
        return (x * RainWindow.TileCells, z * RainWindow.TileCells);
    }

    public void Dispose()
    {
        Texture.Dispose();
        WGPU.BufferRelease(UniformBuffer);
    }
}
