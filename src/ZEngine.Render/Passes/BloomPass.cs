using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>Bloom switches of the current frame, written by the renderer and read by every <see cref="BloomPass"/>.</summary>
public sealed class BloomState
{
    public bool Enabled { get; set; }

    /// <summary>Active pyramid levels (bloom.mips, 1..<see cref="RenderSettings.MaxBloomMips"/>).</summary>
    public int Mips { get; set; } = 1;
}

/// <summary>
/// One level of the bloom pyramid. Down level k (bloom_down.wgsl) writes <c>bloom.down.k</c> at 1 / 2^(k+1) resolution:
/// level 0 prefilters the taa output (<c>hdr.taa</c>; emissive gain, soft threshold, Karis average), higher levels 13-tap
/// downsample the previous level. Up level k (bloom_up.wgsl) writes <c>bloom.up.k</c> = <c>bloom.down.k</c> + tent
/// upsample of <c>bloom.up.k+1</c>. Passes are created for <see cref="RenderSettings.MaxBloomMips"/> levels; levels at or
/// above bloom.mips, and all of them with bloom off, sit the frame out. Timed from down 0 to up 0.
/// </summary>
public sealed class BloomPass : FullscreenPass
{
    public const WGPUTextureFormat Format = WGPUTextureFormat.RGBA16Float;

    private readonly BloomState _state;
    private readonly bool _down;
    private readonly int _level;

    private BloomPass(SceneResources scene, ShadowResources shadows, BloomState state, bool down, int level, PassInput[] inputs, uint timerBegin, uint timerEnd)
        : base(scene, shadows, down ? $"BloomDown{level}" : $"BloomUp{level}", inputs, down ? DownName(level) : UpName(level), Format, timerBegin, timerEnd, true)
    {
        _state = state;
        _down = down;
        _level = level;
    }

    public static string DownName(int level) => $"bloom.down.{level}";

    public static string UpName(int level) => $"bloom.up.{level}";

    /// <summary>Divisor of level <paramref name="level"/> against the render target (2^(level + 1)).</summary>
    public static int Divisor(int level) => 2 << level;

    public static BloomPass Down(SceneResources scene, ShadowResources shadows, BloomState state, int level)
    {
        PassInput[] inputs = level == 0
            ? [new PassInput(TaaPass.Output, WGPUTextureSampleType.Float), new PassInput("gbuffer.material", WGPUTextureSampleType.Uint)]
            : [new PassInput(DownName(level - 1), WGPUTextureSampleType.Float)];
        var begin = level == 0 ? GpuTimer.BloomBegin : WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED;
        return new BloomPass(scene, shadows, state, true, level, inputs, begin, WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED);
    }

    public static BloomPass Up(SceneResources scene, ShadowResources shadows, BloomState state, int level)
    {
        PassInput[] inputs = level + 1 < RenderSettings.MaxBloomMips
            ? [new PassInput(DownName(level), WGPUTextureSampleType.Float), new PassInput(UpName(level + 1), WGPUTextureSampleType.Float)]
            : [new PassInput(DownName(level), WGPUTextureSampleType.Float)];
        var end = level == 0 ? GpuTimer.BloomEnd : WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED;
        return new BloomPass(scene, shadows, state, false, level, inputs, WGPU.WGPU_QUERY_SET_INDEX_UNDEFINED, end);
    }

    protected override bool IsActive => _state.Enabled && _level < _state.Mips;

    protected override ReadOnlySpan<byte> Label => _down ? "bloom_down"u8 : "bloom_up"u8;

    protected override string Source(RenderGraph graph)
    {
        var header = $"const LEVEL: u32 = {_level}u;\n";
        if (_down)
        {
            var first = _level == 0;
            header += $"const FIRST: bool = {(first ? "true" : "false")};\n@group(1) @binding(0) var source: texture_2d<f32>;\n";
            if (first)
                header += "@group(1) @binding(1) var gbuffer_material: texture_2d<u32>;\n@group(1) @binding(2) var linear_sampler: sampler;\n" + EmissiveLookup;
            else
                header += "@group(1) @binding(1) var linear_sampler: sampler;\nfn is_emissive_pixel(pixel: vec2i) -> bool { return false; }\n";
            return SceneSource() + header + ShaderLibrary.Load("bloom_down.wgsl");
        }
        var hasNext = _level + 1 < RenderSettings.MaxBloomMips;
        header += $"const HAS_NEXT: bool = {(hasNext ? "true" : "false")};\n@group(1) @binding(0) var current: texture_2d<f32>;\n";
        if (hasNext)
            header += "@group(1) @binding(1) var next: texture_2d<f32>;\n@group(1) @binding(2) var linear_sampler: sampler;\nfn tent_upsample(uv: vec2f) -> vec3f { return tent9(next, linear_sampler, uv); }\n";
        else
            header += "@group(1) @binding(1) var linear_sampler: sampler;\nfn tent_upsample(uv: vec2f) -> vec3f { return vec3f(0.0); }\n";
        return SceneSource() + header + ShaderLibrary.Load("bloom_up.wgsl");
    }

    /// <summary>Level 0: material bit 15 of a G-buffer pixel (higher levels have no G-buffer input).</summary>
    private const string EmissiveLookup = """
        fn is_emissive_pixel(pixel: vec2i) -> bool {
            return (textureLoad(gbuffer_material, pixel, 0).a & EMISSIVE_BIT) != 0u;
        }

        """;
}
