#if DEBUG
using ZEngine.WebGPU;

namespace ZEngine.Render;

/// <summary>
/// Result of a hot reload rebuild. <see cref="Rebuilt"/> lists the replaced passes; <see cref="NotRebuildable"/> the
/// affected passes added without a factory; <see cref="Error"/> is set when nothing was replaced past
/// <see cref="FailedPass"/> (a <see cref="ShaderCompileException"/> carries the file and line). The passes that were
/// not replaced keep running with their previous pipelines.
/// </summary>
public sealed record GraphRebuild(IReadOnlyList<string> Rebuilt, IReadOnlyList<string> NotRebuildable, int Shaders, Exception? Error = null, string? FailedPass = null)
{
    public static readonly GraphRebuild None = new([], [], 0);
}

/// <summary>
/// Hot reload of passes (development builds). The graph records, per pass, every shader module it created (label and
/// assembled source with <see cref="ShaderLibrary"/> file markers), so a changed .wgsl file maps to the passes that
/// include it. <see cref="ReloadShaders"/> first compiles each affected module with the new file text substituted;
/// only when all compile does it create fresh pass instances from their factories and swap them in.
/// </summary>
public sealed unsafe partial class RenderGraph
{
    private readonly Dictionary<int, List<(string Label, string Source)>> _shaderSources = [];

    partial void BeginShaderTracking() => _gpu.ShaderLog = [];

    partial void EndShaderTracking(int index)
    {
        var log = _gpu.ShaderLog ?? [];
        _gpu.ShaderLog = null;
        if (_shaderSources.TryGetValue(index, out var list))
            list.AddRange(log);
        else
            _shaderSources[index] = log;
    }

    partial void HoldShaderTracking(PendingPass pending)
    {
        pending.Shaders = _gpu.ShaderLog;
        _gpu.ShaderLog = null;
    }

    partial void AttachShaderTracking(PendingPass pending, int index)
    {
        if (pending.Shaders is List<(string Label, string Source)> log)
            _shaderSources[index] = log;
    }

    /// <summary>
    /// Rebuilds the passes whose shaders include one of <paramref name="files"/> (names as in Shaders/, e.g.
    /// <c>lighting.wgsl</c>), reading the new text through <see cref="ShaderLibrary.Load"/>. Compile errors are
    /// tolerated (<see cref="GpuDevice.TolerateErrorsSince"/>) and returned; the old passes then stay.
    /// </summary>
    public GraphRebuild ReloadShaders(IReadOnlyCollection<string> files)
    {
        var affected = _shaderSources.Where(pair => pair.Value.Any(shader => Includes(shader.Source, files))).Select(pair => pair.Key).Order().ToList();
        if (affected.Count == 0)
            return GraphRebuild.None;
        var loaded = files.ToDictionary(file => file, ShaderLibrary.Load, StringComparer.Ordinal);
        var shaders = 0;
        foreach (var index in affected)
        {
            foreach (var (label, source) in _shaderSources[index].Where(shader => Includes(shader.Source, files)))
            {
                var error = Check(label, loaded.Aggregate(source, (text, file) => ShaderLibrary.Substitute(text, file.Key, file.Value)));
                if (error != null)
                    return new GraphRebuild([], [], 0, error, _passes[index].Name);
                shaders++;
            }
        }
        return Rebuild(affected, shaders);
    }

    /// <summary>Rebuilds every pass <paramref name="select"/> picks (layer 2: a pass type's code changed).</summary>
    public GraphRebuild RebuildPasses(Func<IRenderPass, bool> select) => Rebuild([.. Enumerable.Range(0, _passes.Count).Where(index => select(_passes[index]))], 0);

    /// <summary>Puts <paramref name="fresh"/> in the place of <paramref name="old"/>, which is disposed (a pass added without a factory).</summary>
    internal void Replace(IRenderPass old, IRenderPass fresh)
    {
        var index = _passes.IndexOf(old);
        _shaderSources.Remove(index);
        BeginShaderTracking();
        fresh.Setup(this);
        EndShaderTracking(index);
        _passes[index] = fresh;
        old.Dispose();
    }

    private static bool Includes(string source, IReadOnlyCollection<string> files) => ShaderLibrary.Includes(source).Any(files.Contains);

    private ShaderCompileException? Check(string label, string source)
    {
        var errors = _gpu.ErrorCount;
        try
        {
            WGPU.ShaderModuleRelease(_gpu.CreateShader($"{label} (hot reload check)", source));
            return null;
        }
        catch (ShaderCompileException e)
        {
            _gpu.TolerateErrorsSince(errors);
            return e;
        }
    }

    private GraphRebuild Rebuild(List<int> indices, int shaders)
    {
        var rebuilt = new List<string>();
        var fixedPasses = new List<string>();
        foreach (var index in indices)
        {
            if (_factories[index] == null)
            {
                fixedPasses.Add(_passes[index].Name);
                continue;
            }
            var error = RebuildPass(index);
            if (error != null)
                return new GraphRebuild(rebuilt, fixedPasses, shaders, error, _passes[index].Name);
            rebuilt.Add(_passes[index].Name);
        }
        return new GraphRebuild(rebuilt, fixedPasses, shaders);
    }

    private Exception? RebuildPass(int index)
    {
        var errors = _gpu.ErrorCount;
        var log = new List<(string Label, string Source)>();
        _gpu.ShaderLog = log;
        IRenderPass? pass = null;
        try
        {
            pass = _factories[index]!();
            pass.Setup(this);
        }
        catch (Exception e)
        {
            // Pipeline or layout errors past the shader check (e.g. a binding the layout does not declare).
            _gpu.ShaderLog = null;
            _gpu.TolerateErrorsSince(errors);
            pass?.Dispose();
            return e;
        }
        _shaderSources[index] = log;
        _gpu.ShaderLog = null;
        _passes[index].Dispose();
        _passes[index] = pass;
        return null;
    }
}
#endif
