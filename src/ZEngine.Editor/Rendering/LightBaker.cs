using System.Diagnostics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;

namespace ZEngine.Editor;

/// <summary>What the indirect light on screen belongs to.</summary>
public enum LightState
{
    /// <summary>The probes match the scene (or it uses none).</summary>
    Current,
    /// <summary>The scene changed; the bake starts when the edits pause.</summary>
    Waiting,
    Baking,
}

/// <summary>
/// Bakes the probe grid in the background while the scene is edited. A change only marks the light as old; the bake starts
/// after <see cref="Quiet"/> without another one and gives way to the next. It loads the scene again by itself, the way the
/// game does, so it shares nothing with the drawn scene and its cache entry is the one the game looks for later. The
/// parameter file is read on the calling thread when the bake starts: saving renames over it, and the bake thread must
/// not have it open then (<see cref="SafeFile"/>).
/// </summary>
public sealed class LightBaker : IDisposable
{
    /// <summary>Time without changes before a bake starts.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(0.8);

    private sealed record Result(ProbeVolume? Volume, string? Error, double Seconds);

    private readonly SceneBuilder _builder;
    private readonly Func<RenderSettings> _settings;
    private readonly string _bakeDirectory;
    private ComposedScene? _scene;
    private long _changedAt;
    private Task<Result>? _task;
    private CancellationTokenSource? _cancel;

    /// <param name="settings">A copy of the current render settings (read on another thread).</param>
    public LightBaker(SceneBuilder builder, Func<RenderSettings> settings, string bakeDirectory)
    {
        _builder = builder;
        _settings = settings;
        _bakeDirectory = bakeDirectory;
    }

    public LightState State { get; private set; }

    /// <summary>Why the last bake failed, or null.</summary>
    public string? Error { get; private set; }

    /// <summary>Length of the last finished bake.</summary>
    public double LastSeconds { get; private set; }

    /// <summary>The scene changed in a way the light depends on.</summary>
    /// <param name="now">Start without waiting for a pause (a scene was opened).</param>
    public void Request(ComposedScene scene, bool now = false)
    {
        _cancel?.Cancel();
        _scene = scene;
        _changedAt = now ? 0 : Stopwatch.GetTimestamp();
        State = LightState.Waiting;
    }

    /// <summary>The light is no longer wanted: a running bake is dropped.</summary>
    public void Stop()
    {
        _cancel?.Cancel();
        State = LightState.Current;
        Error = null;
    }

    /// <summary>Call once per frame; <paramref name="hold"/> keeps a bake from starting (a drag is going on). Returns true with the new grid when one is ready.</summary>
    public bool Poll(bool hold, out ProbeVolume? volume)
    {
        volume = null;
        if (_task is { IsCompleted: true } done)
        {
            _task = null;
            if (!_cancel!.IsCancellationRequested)
            {
                State = LightState.Current;
                Error = done.Result.Error;
                LastSeconds = done.Result.Seconds;
                volume = done.Result.Volume;
                return Error == null;
            }
        }
        if (hold || State != LightState.Waiting || _task != null || Stopwatch.GetElapsedTime(_changedAt) < Quiet)
            return false;
        Start(_scene!);
        return false;
    }

    private void Start(ComposedScene scene)
    {
        var settings = _settings();
        ParamFile? file;
        try
        {
            file = _builder.ReadParams();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            // Half written or broken: no bake until the next change, like a scene that does not load.
            State = LightState.Current;
            Error = e.Message;
            return;
        }
        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        State = LightState.Baking;
        // One background task per bake, so the editor keeps drawing; the bake inside runs on WorkerPool (docs/性能与资源设计.md 3.4).
#pragma warning disable RS0030
        _task = Task.Run(() => Bake(scene, settings, file, token));
#pragma warning restore RS0030
    }

    private Result Bake(ComposedScene composed, RenderSettings settings, ParamFile? file, CancellationToken cancel)
    {
        var start = Stopwatch.GetTimestamp();
        if (!settings.ProbeEnabled)
            return new Result(null, null, 0);
        try
        {
            var scene = _builder.Load(composed, new SceneCache { Broken = [] }, TextWriter.Null, file);
            scene.EnsureLight(TextWriter.Null);
            cancel.ThrowIfCancellationRequested();
            if (scene.Instances.Count == 0)
                return new Result(null, null, 0);
            var hash = ProbeCache.ComputeHash(scene.SourceHash, ProbeCache.BakeKey(settings, scene.Lights, scene.PaletteOpen) + ProbeCache.LightKey(scene.Lights));
            var path = ProbeCache.PathFor(_bakeDirectory, scene.Name);
            if (ProbeCache.TryLoad(path, hash, out var cached))
                return new Result(cached, null, Stopwatch.GetElapsedTime(start).TotalSeconds);
            // The bake runs on WorkerPool, whose thread count leaves cores to the window and the desktop.
            var volume = ProbeBaker.Bake(scene, settings, null, cancel);
            Save(path, hash, volume);
            return new Result(volume, null, Stopwatch.GetElapsedTime(start).TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            return new Result(null, null, 0);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new Result(null, e.Message, 0);
        }
    }

    private static void Save(string path, byte[] hash, ProbeVolume volume)
    {
        try
        {
            ProbeCache.Save(path, hash, volume);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"probes: cache not written: {e.Message}");
        }
    }

    public void Dispose()
    {
        _cancel?.Cancel();
        _task?.Wait();
        _cancel?.Dispose();
    }
}
