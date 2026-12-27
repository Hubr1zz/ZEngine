#if DEBUG
using System.Diagnostics;
using System.Text.RegularExpressions;
using ZEngine.Core.HotReload;

namespace ZEngine.Render;

/// <summary>
/// Hot reload layer 1 for a renderer (development builds, window runs): polls the WGSL source folder
/// (<see cref="ShaderLibrary.SourceDirectory"/>, which the host sets before building the <see cref="Renderer"/>) and the
/// image files scene textures were decoded from (<see cref="TextureImage.SourcePath"/>). A changed file is handled once
/// its timestamp and size held still for one poll (editors write in steps). WGSL: the passes that include the file are
/// rebuilt (<see cref="RenderGraph.ReloadShaders"/>); on a compile error they keep running with the previous version.
/// Textures: re-decoded and uploaded in place (<see cref="SceneResources.ReplaceTexture"/>); a size change needs a
/// restart. Probes are not re-baked for texture edits.
/// </summary>
public sealed partial class RenderHotReload
{
    private const string ShaderKind = "着色器";
    private const string TextureKind = "贴图";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    private Renderer _renderer;
    private readonly Func<string, string> _relative;
    private readonly Dictionary<string, (DateTime Write, long Length)> _stamps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime Write, long Length)> _pending = new(StringComparer.OrdinalIgnoreCase);
    private long _nextPoll;

    /// <param name="relative">Turns a full path into the form used in the log (repo-relative).</param>
    public RenderHotReload(Renderer renderer, Func<string, string> relative)
    {
        _renderer = renderer;
        _relative = relative;
        foreach (var path in WatchedFiles())
            _stamps[path] = Stamp(path);
    }

    /// <summary>Applies changes to another renderer from now on.</summary>
    public void Use(Renderer renderer) => _renderer = renderer;

    /// <summary>Checks the files (at most every 200 ms) and applies stable changes; returns what happened.</summary>
    public List<HotReloadRecord> Poll()
    {
        var records = new List<HotReloadRecord>();
        var now = Stopwatch.GetTimestamp();
        if (now < _nextPoll)
            return records;
        _nextPoll = now + (long)(PollInterval.TotalSeconds * Stopwatch.Frequency);
        var ready = new List<string>();
        foreach (var path in WatchedFiles())
        {
            var stamp = Stamp(path);
            if (!_stamps.TryGetValue(path, out var known))
            {
                _stamps[path] = stamp;
                continue;
            }
            if (stamp == known)
            {
                _pending.Remove(path);
                continue;
            }
            if (_pending.TryGetValue(path, out var waiting) && waiting == stamp)
            {
                ready.Add(path);
                continue;
            }
            _pending[path] = stamp;
        }
        if (ready.Count == 0)
            return records;
        foreach (var path in ready)
        {
            _stamps[path] = _pending[path];
            _pending.Remove(path);
        }
        var shaders = ready.Where(IsShader).ToList();
        if (shaders.Count > 0)
            records.AddRange(ReloadShaders(shaders));
        foreach (var path in ready.Where(path => !IsShader(path)))
            records.Add(ReloadTexture(path));
        return records;
    }

    /// <summary>Layer 2: rebuilds the passes whose type (or a base type) is among <paramref name="types"/>, so changed Setup code runs.</summary>
    public HotReloadRecord? RebuildPasses(IReadOnlyCollection<Type> types)
    {
        var result = _renderer.Graph.RebuildPasses(pass => types.Any(type => type.IsInstanceOfType(pass)));
        if (result.Error == null)
            _renderer.DropReflection();
        if (result.Error != null)
            return new HotReloadRecord(HotReloadLayer.Code, HotReloadOutcome.Failed, "pass", result.FailedPass ?? "?", $"重建 pass 失败，继续使用旧版本：{FirstLine(result.Error.Message)}") { Detail = result.Error.ToString(), Key = "pass" };
        if (result.Rebuilt.Count == 0)
            return null;
        return new HotReloadRecord(HotReloadLayer.Code, HotReloadOutcome.Applied, "pass", string.Join(", ", result.Rebuilt), $"代码改动后重建 {result.Rebuilt.Count} 个 pass") { Count = result.Rebuilt.Count, Key = "pass" };
    }

    private static bool IsShader(string path) => path.EndsWith(".wgsl", StringComparison.OrdinalIgnoreCase);

    private IEnumerable<string> WatchedFiles()
    {
        if (ShaderLibrary.SourceDirectory != null && Directory.Exists(ShaderLibrary.SourceDirectory))
        {
            foreach (var path in Directory.EnumerateFiles(ShaderLibrary.SourceDirectory, "*.wgsl"))
                yield return Path.GetFullPath(path);
        }
        foreach (var image in TextureImages())
            yield return image.SourcePath!;
    }

    private IEnumerable<TextureImage> TextureImages()
    {
        var scene = _renderer.Resources.Scene;
        foreach (var image in scene.Textures.Append(scene.DecalAtlas))
        {
            if (image?.SourcePath != null && image.Reload != null)
                yield return image;
        }
    }

    private IEnumerable<HotReloadRecord> ReloadShaders(List<string> paths)
    {
        var start = Stopwatch.GetTimestamp();
        var names = paths.Select(path => Path.GetFileName(path)).ToList();
        var file = _relative(paths[0]);
        if (paths.Count > 1)
            file = $"{file} 等 {paths.Count} 个";
        var result = _renderer.Graph.ReloadShaders(names);
        if (result.Error is ShaderCompileException compile)
        {
            var errorPath = compile.File == null ? paths[0] : Path.Combine(ShaderLibrary.SourceDirectory!, compile.File);
            yield return new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Failed, ShaderKind, _relative(errorPath), $"{ErrorSummary(compile.Error)}（{result.FailedPass} 继续使用上一个可用版本）")
            {
                Line = compile.Line,
                Column = compile.Column,
                Detail = compile.Error,
                FullPath = errorPath,
                Key = ShaderKind,
            };
            yield break;
        }
        if (result.Error != null)
        {
            yield return new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Failed, ShaderKind, file, $"重建 {result.FailedPass} 失败，继续使用上一个可用版本：{FirstLine(result.Error.Message)}") { Detail = result.Error.ToString(), FullPath = paths[0], Key = ShaderKind };
            yield break;
        }
        foreach (var name in result.NotRebuildable)
            yield return new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.NeedsRestart, ShaderKind, file, $"pass {name} 没有用工厂注册（RenderGraph.Add(() => ...)），无法热重建") { Key = $"pass:{name}" };
        if (result.Rebuilt.Count == 0 && result.NotRebuildable.Count == 0)
        {
            yield return new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Info, ShaderKind, file, "没有 pass 引用这个文件，未重建") { FullPath = paths[0] };
            yield break;
        }
        _renderer.DropReflection();
        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        yield return new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Applied, ShaderKind, file, $"重建 {result.Rebuilt.Count} 个 pass（{string.Join(", ", result.Rebuilt)}），{result.Shaders} 个模块，{ms:F0} ms")
        {
            Count = Math.Max(paths.Count, 1),
            FullPath = paths[0],
            Key = ShaderKind,
        };
    }

    private HotReloadRecord ReloadTexture(string path)
    {
        var file = _relative(path);
        var old = TextureImages().FirstOrDefault(image => string.Equals(image.SourcePath, path, StringComparison.OrdinalIgnoreCase));
        if (old == null)
            return new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Info, TextureKind, file, "贴图已不在场景中");
        TextureImage fresh;
        try
        {
            fresh = old.Reload!();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or FormatException)
        {
            return new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Failed, TextureKind, file, $"解码失败，继续使用旧贴图：{FirstLine(e.Message)}") { Detail = e.ToString(), FullPath = path };
        }
        var reason = _renderer.Resources.ReplaceTexture(old, fresh);
        if (reason != null)
            return new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.NeedsRestart, TextureKind, file, reason) { FullPath = path };
        return new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Applied, TextureKind, file, $"重新上传 {fresh.Width}x{fresh.Height}，{fresh.Mips.Count} 级 mip") { FullPath = path };
    }

    /// <summary>The most telling part of a naga/wgpu error, e.g. <c>parsing error: expected expression, found ";"</c>; else its first line.</summary>
    private static string ErrorSummary(string error)
    {
        var lines = error.Replace("\r", "").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        foreach (var line in lines.Where(line => !line.StartsWith("wgpu error", StringComparison.OrdinalIgnoreCase)))
        {
            var match = NamedError().Match(line);
            if (match.Success)
                return match.Value;
        }
        return lines.FirstOrDefault() ?? "未知错误";
    }

    [GeneratedRegex(@"(\w+ )?error: .*", RegexOptions.IgnoreCase)]
    private static partial Regex NamedError();

    private static string FirstLine(string text) => text.Replace("\r", "").Split('\n')[0];

    private static (DateTime Write, long Length) Stamp(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            return (DateTime.MinValue, -1);
        return (info.LastWriteTimeUtc, info.Length);
    }
}
#endif
