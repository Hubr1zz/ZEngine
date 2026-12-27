using Roslyn.Utilities;
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Declared graph texture. Width 0 = sized to the render target divided by <see cref="Divisor"/> (rounded up; 2D, one
/// layer); otherwise a fixed-size array. <see cref="Storage"/> adds storage binding usage (written by a compute pass),
/// <see cref="CopyTarget"/> copy destination usage (filled by a texture copy, not drawn).
/// </summary>
public readonly record struct GraphResource(WGPUTextureFormat Format, int Width, int Height, int Layers, bool IsArray, int Divisor = 1, bool Storage = false, bool CopyTarget = false)
{
    public bool IsTargetSized => Width == 0;
}

/// <summary>
/// A pass that exists but has no place in the frame yet (<see cref="RenderGraph.Create"/>): the caller can look at what
/// it reads and writes before deciding what runs ahead of it, then hands it to <see cref="RenderGraph.Place"/>.
/// </summary>
public sealed class PendingPass
{
    internal PendingPass(IRenderPass pass, Func<IRenderPass>? factory)
    {
        Pass = pass;
        Factory = factory;
    }

    public IRenderPass Pass { get; }

    internal Func<IRenderPass>? Factory { get; }

    /// <summary>Hot reload (development builds): the shader modules the pass created so far.</summary>
    internal object? Shaders { get; set; }
}

/// <summary>
/// Runs an ordered list of passes each frame. Owns the named textures (target-sized ones are rebuilt on resize, fixed-size
/// arrays when redeclared with a different size) and validates at setup that every read resource was written by an
/// earlier pass. No aliasing, no reordering. Passes added through a factory (<see cref="Add(Func{IRenderPass})"/>) can be
/// rebuilt while running (hot reload, development builds: <see cref="RenderGraph"/>.<c>RebuildPasses</c>); the graph
/// then also records which shader files each pass compiled. Passes placed as timed (the passes of render features) each
/// get a GPU span of their own (<see cref="PassSpans"/>, <see cref="PassContext.SpanWrites"/>).
/// </summary>
public sealed unsafe partial class RenderGraph : IDisposable
{
    /// <summary>Resource name of the final render target (owned by the <see cref="RenderTarget"/>, not the graph).</summary>
    public const string Target = "target";

    private readonly GpuDevice _gpu;
    private readonly List<IRenderPass> _passes = [];
    private readonly List<Func<IRenderPass>?> _factories = [];
    /// <summary>Per pass: its index in <see cref="_spanNames"/>, or -1 for a pass without a span of its own.</summary>
    private readonly List<int> _spanOf = [];
    private readonly List<string> _spanNames = [];
    private GpuSpanTimer? _passSpans;
    private readonly Dictionary<string, GraphResource> _resources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GpuTexture> _textures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GpuTexture?> _imports = new(StringComparer.Ordinal);
    private bool _isSetup;

    public RenderGraph(GpuDevice gpu, GBufferLayout layout)
    {
        _gpu = gpu;
        Layout = layout;
        foreach (var channel in layout.All)
            Declare(channel.Name, channel.Format);
    }

    /// <summary>The graph draws into its own textures only: no pass has to write <see cref="Target"/>.</summary>
    public bool IsOffscreen { get; init; }

    public GBufferLayout Layout { get; }

    public GpuDevice Gpu => _gpu;

    public WGPUTextureFormat TargetFormat { get; private set; }

    public int Width { get; private set; }

    public int Height { get; private set; }

    /// <summary>Incremented whenever textures are (re)allocated; passes rebuild bind groups when it changes.</summary>
    public int Generation { get; private set; }

    public IReadOnlyList<IRenderPass> Passes => _passes;

    /// <summary>
    /// Declares (or redeclares) a texture sized to the render target / <paramref name="divisor"/> (2 = half resolution).
    /// Redeclaring with a different description reallocates it and bumps <see cref="Generation"/>.
    /// </summary>
    public void Declare(string name, WGPUTextureFormat format, int divisor = 1) => Redeclare(name, new GraphResource(format, 0, 0, 1, false, Math.Max(divisor, 1)));

    /// <summary>
    /// Declares (or redeclares) a target-sized texture that a compute pass writes as a storage texture (no render
    /// attachment usage, so storage-only formats work).
    /// </summary>
    public void DeclareStorage(string name, WGPUTextureFormat format, int divisor = 1) => Redeclare(name, new GraphResource(format, 0, 0, 1, false, Math.Max(divisor, 1), true));

    /// <summary>
    /// Declares (or redeclares) a fixed-size 2D array texture. Redeclaring with a different description reallocates it
    /// right away and bumps <see cref="Generation"/> so readers rebuild their bind groups.
    /// </summary>
    public void DeclareArray(string name, WGPUTextureFormat format, int width, int height, int layers) => Redeclare(name, new GraphResource(format, width, height, layers, true));

    /// <summary>Declares (or redeclares) a target-sized texture that is filled by copying another texture into it.</summary>
    public void DeclareCopy(string name, WGPUTextureFormat format) => Redeclare(name, new GraphResource(format, 0, 0, 1, false, 1, false, true));

    /// <summary>
    /// Makes a texture of another graph readable here under <paramref name="name"/>. Name it before <see cref="Setup"/>, give the
    /// texture before every <see cref="Execute"/>; a new one bumps <see cref="Generation"/>.
    /// </summary>
    internal void Import(string name, GpuTexture? texture = null)
    {
        if (_imports.TryGetValue(name, out var existing) && existing == texture)
            return;
        _imports[name] = texture;
        Generation++;
    }

    /// <summary>Size of a target-sized resource at the current target size.</summary>
    public (int Width, int Height) SizeOf(string name)
    {
        var resource = _resources[name];
        if (!resource.IsTargetSized)
            return (resource.Width, resource.Height);
        return (Math.Max(1, (Width + resource.Divisor - 1) / resource.Divisor), Math.Max(1, (Height + resource.Divisor - 1) / resource.Divisor));
    }

    private void Redeclare(string name, GraphResource resource)
    {
        if (_resources.TryGetValue(name, out var existing) && existing == resource)
            return;
        _resources[name] = resource;
        if (!_textures.Remove(name, out var texture))
            return;
        texture.Dispose();
        _textures[name] = Allocate(name, resource);
        Generation++;
    }

    /// <summary>Most passes with a GPU span of their own (<see cref="GpuSpanTimer"/> holds 32); later ones run untimed.</summary>
    public const int MaxTimedPasses = 32;

    /// <summary>Adds a pass that cannot be rebuilt while running (prefer <see cref="Add(Func{IRenderPass})"/>).</summary>
    public void Add(IRenderPass pass) => Place(new PendingPass(pass, null));

    /// <summary>Adds a pass created by <paramref name="factory"/> now; hot reload calls the factory again to rebuild it.</summary>
    public void Add(Func<IRenderPass> factory) => Place(Create(factory));

    /// <summary>Creates a pass with <paramref name="factory"/> without giving it a place yet (<see cref="Place"/>).</summary>
    public PendingPass Create(Func<IRenderPass> factory)
    {
        ThrowIfSetup();
        BeginShaderTracking();
        var pending = new PendingPass(factory(), factory);
        HoldShaderTracking(pending);
        return pending;
    }

    /// <summary>A pass that exists already and cannot be rebuilt while running, for <see cref="Place"/>.</summary>
    public PendingPass Hold(IRenderPass pass) => new(pass, null);

    /// <summary>
    /// Appends <paramref name="pending"/> to the frame. <paramref name="timed"/> gives it a GPU span named after the pass,
    /// which it writes with <see cref="PassContext.SpanWrites"/>.
    /// </summary>
    public void Place(PendingPass pending, bool timed = false)
    {
        ThrowIfSetup();
        var span = -1;
        if (timed && _spanNames.Count < MaxTimedPasses)
        {
            span = _spanNames.Count;
            _spanNames.Add(pending.Pass.Name);
        }
        _passes.Add(pending.Pass);
        _factories.Add(pending.Factory);
        _spanOf.Add(span);
        AttachShaderTracking(pending, _passes.Count - 1);
    }

    private void ThrowIfSetup()
    {
        if (_isSetup)
            throw new InvalidOperationException("passes must be added before Setup");
    }

    /// <summary>GPU times of the timed passes by pass name; null until <see cref="EnableTiming"/> (or without timed passes).</summary>
    public GpuSpanTimer? PassSpans => _passSpans;

    /// <summary>Starts measuring the timed passes; does nothing without timestamp support or timed passes.</summary>
    public void EnableTiming()
    {
        if (_passSpans != null || _spanNames.Count == 0 || !_gpu.HasTimestamps)
            return;
        _passSpans = new GpuSpanTimer(_gpu, [.. _spanNames]);
    }

    /// <summary>Timestamp writes for the span of pass <paramref name="pass"/>; null while timing is off or the pass has no span.</summary>
    internal WGPUPassTimestampWrites* SpanWrites(int pass, bool begin, bool end)
    {
        if (_passSpans == null || pass < 0 || _spanOf[pass] < 0)
            return null;
        return _passSpans.Writes(_spanOf[pass], begin, end);
    }

    /// <summary>The first pass of type <typeparamref name="T"/> (passes can be replaced by hot reload, so do not keep the instance).</summary>
    public T Find<T>() where T : class, IRenderPass
    {
        foreach (var pass in _passes)
        {
            if (pass is T found)
                return found;
        }
        throw new KeyNotFoundException($"render graph: no pass of type {typeof(T).Name}");
    }

    /// <summary>Hot reload (development builds): starts recording the shaders the next pass creates.</summary>
    partial void BeginShaderTracking();

    /// <summary>Hot reload (development builds): files the recorded shaders included belong to pass <paramref name="index"/>.</summary>
    partial void EndShaderTracking(int index);

    /// <summary>Hot reload (development builds): the shaders recorded since <see cref="BeginShaderTracking"/> wait on <paramref name="pending"/>.</summary>
    partial void HoldShaderTracking(PendingPass pending);

    /// <summary>Hot reload (development builds): the shaders waiting on <paramref name="pending"/> belong to pass <paramref name="index"/>.</summary>
    partial void AttachShaderTracking(PendingPass pending, int index);

    /// <summary>Validates read-after-write order and declarations, then sets up each pass.</summary>
    public void Setup(WGPUTextureFormat targetFormat)
    {
        Validate();
        TargetFormat = targetFormat;
        for (var i = 0; i < _passes.Count; i++)
        {
            BeginShaderTracking();
            _passes[i].Setup(this);
            EndShaderTracking(i);
        }
        _isSetup = true;
    }

    public void Validate()
    {
        var written = new HashSet<string>(_imports.Keys, StringComparer.Ordinal);
        foreach (var pass in _passes)
        {
            foreach (var read in pass.Reads)
            {
                if (!written.Contains(read))
                    throw new InvalidOperationException($"render graph: pass '{pass.Name}' reads '{read}' which no earlier pass writes");
            }
            foreach (var write in pass.Writes)
            {
                if (write != Target && !_resources.ContainsKey(write))
                    throw new InvalidOperationException($"render graph: pass '{pass.Name}' writes undeclared resource '{write}'");
                written.Add(write);
            }
        }
        if (!IsOffscreen && !written.Contains(Target))
            throw new InvalidOperationException($"render graph: no pass writes '{Target}'");
    }

    /// <summary>Allocates every written resource (target-sized ones at the target size); no-op when the size is unchanged.</summary>
    public void Resize(int width, int height)
    {
        if (width == Width && height == Height && _textures.Count > 0)
            return;
        ReleaseTextures();
        Width = width;
        Height = height;
        foreach (var pass in _passes)
        {
            foreach (var name in pass.Writes)
            {
                if (name == Target || _textures.ContainsKey(name))
                    continue;
                _textures[name] = Allocate(name, _resources[name]);
            }
        }
        Generation++;
    }

    private GpuTexture Allocate(string name, GraphResource resource)
    {
        // CopySrc lets tests and debug tools read intermediate textures back (GpuDrivenCullTests reads depth).
        var usage = WGPU.WGPUTextureUsage_RenderAttachment | WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopySrc;
        if (resource.Storage)
            usage = WGPU.WGPUTextureUsage_StorageBinding | WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopySrc;
        if (resource.CopyTarget)
            usage = WGPU.WGPUTextureUsage_CopyDst | WGPU.WGPUTextureUsage_TextureBinding | WGPU.WGPUTextureUsage_CopySrc;
        if (resource.IsTargetSized)
        {
            var (width, height) = SizeOf(name);
            return new GpuTexture(_gpu, name, width, height, resource.Format, usage);
        }
        return new GpuTexture(_gpu, name, resource.Width, resource.Height, resource.Format, usage, resource.Layers, 1, resource.IsArray);
    }

    public GpuTexture Texture(string name)
    {
        if (_textures.TryGetValue(name, out var texture))
            return texture;
        if (_imports.TryGetValue(name, out var imported) && imported != null)
            return imported;
        throw new KeyNotFoundException($"render graph: resource '{name}' is not allocated");
    }

    [PerformanceSensitive("docs/性能与资源设计.md#7")]
    public void Execute(WGPUCommandEncoderImpl* encoder, WGPUTextureViewImpl* targetView, GpuTimer? timer = null)
    {
        for (var i = 0; i < _passes.Count; i++)
            _passes[i].Execute(new PassContext(this, encoder, targetView, timer, i));
    }

    private void ReleaseTextures()
    {
        foreach (var texture in _textures.Values)
            texture.Dispose();
        _textures.Clear();
    }

    public void Dispose()
    {
        foreach (var pass in _passes)
            pass.Dispose();
        _passes.Clear();
        ReleaseTextures();
        _passSpans?.Dispose();
        _passSpans = null;
    }
}
