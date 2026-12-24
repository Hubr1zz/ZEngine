#if DEBUG
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using ZEngine.Core;
using ZEngine.Core.HotReload;
using ZEngine.Render;
using ZEngine.Runtime;
using ZEngine.Simulation;
using ZEngine.Tools;

namespace ZTestbed;

/// <summary>
/// Hot reload of a window run (development builds; <c>预研规划.md</c> 第 7 节"S1 补充：热重载分层", 表现见
/// <c>引擎内表现设计.md</c> 第 9 条). Owns the journal (<c>&lt;out&gt;/hotreload.log</c>) and per frame collects:
/// layer 1 from the renderer (WGSL, textures; <see cref="RenderHotReload"/>) and from the host (params, palettes);
/// layer 2 from <see cref="CodeUpdates"/> (rebuilds passes of changed types, re-applies params) and from the dotnet watch
/// output (<see cref="WatchLog"/>: rude edits, compile errors). <see cref="Restart"/> implements 重启并回放: through
/// <c>tools/watch.ps1</c> when it launched us (control file), otherwise a new <c>dotnet run</c> after this process exits.
/// </summary>
internal sealed class HotReloadHost
{
    /// <summary>Set by tools/watch.ps1: file the app writes "restart" plus the new arguments (one per line) or "quit" into.</summary>
    public const string ControlVariable = "ZENGINE_HOTRELOAD_CONTROL";

    /// <summary>Set by tools/watch.ps1: the files dotnet watch's stdout and stderr go to, separated by <see cref="Path.PathSeparator"/>.</summary>
    public const string WatchLogVariable = "ZENGINE_WATCH_LOG";

    private readonly string _outDir;
    private readonly string? _root;
    private readonly RenderHotReload _render;
    private readonly WatchLog[] _watchLogs = [];
    private readonly ParamWatcher? _params;
    private readonly Action<ParamFile> _applyParams;
    private readonly string? _control;
    private int _paramsVersion;
    private int _paramsErrorVersion;

    public HotReloadHost(string outDir, string? root, Renderer renderer, ParamWatcher? watcher, Action<ParamFile> applyParams)
    {
        _outDir = outDir;
        _root = root;
        _params = watcher;
        _applyParams = applyParams;
        Journal = new HotReloadJournal(Path.Combine(outDir, HotReloadJournal.FileName), Console.Out, root);
        _render = new RenderHotReload(renderer, Journal.Relative);
        _control = Environment.GetEnvironmentVariable(ControlVariable);
        var watchLogs = Environment.GetEnvironmentVariable(WatchLogVariable);
        if (watchLogs != null)
            _watchLogs = [.. watchLogs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(path => new WatchLog(path, Journal))];
        _paramsVersion = watcher?.Version ?? 0;
        _paramsErrorVersion = watcher?.ErrorVersion ?? 0;
        var shaders = ShaderLibrary.SourceDirectory == null ? "嵌入资源（找不到源目录，WGSL 不热重载）" : Journal.Relative(ShaderLibrary.SourceDirectory);
        Console.WriteLine($"hotreload: log {Journal.LogPath}; shaders from {shaders}; code updates {(Environment.GetEnvironmentVariable("DOTNET_WATCH") == "1" ? "via dotnet watch" : "off (start with tools/watch.ps1)")}");
    }

    public HotReloadJournal Journal { get; }

    /// <summary>Called after a code hot reload, for what is registered once (editor extensions).</summary>
    public Action? CodeUpdated { get; init; }

    /// <summary>The editor made another renderer: shaders and textures reload there from now on.</summary>
    public void Use(Renderer renderer) => _render.Use(renderer);

    /// <summary>True when started by tools/watch.ps1 (restart keeps layer 2 hot reload).</summary>
    public bool UnderLauncher => _control != null;

    /// <summary>Reads WGSL from the source folder from now on; call before the <see cref="Renderer"/> is built.</summary>
    public static void UseShaderSources(string? root)
    {
        if (root == null)
            return;
        var directory = Path.Combine(root, "src", "ZEngine.Render", "Shaders");
        if (Directory.Exists(directory))
            ShaderLibrary.SourceDirectory = directory;
    }

    /// <summary>Tooltip of 重启并回放: what it restores and what it cannot.</summary>
    public string RestartTooltip(bool play)
    {
        var lines = new List<string> { "重新编译并冷启动，相机回到点击时的位置。" };
        if (play)
            lines.Add("模拟用这次的全部输入从 tick 0 快进到点击时的 tick；新代码可能让结果不同。");
        else
            lines.Add("当前不是 --play，没有模拟可回放。");
        lines.Add("不保留：未保存的调参改动、面板开关、正在写的反馈备注。");
        if (UnderLauncher)
            lines.Add("由 tools/watch.ps1 重启，重启后仍有代码热重载。");
        else
            lines.Add("不是用 tools/watch.ps1 启动的：在新的 dotnet run 里重启，新进程没有代码热重载。");
        return string.Join('\n', lines);
    }

    /// <summary>Per frame: collects layer 1 and layer 2 results into the journal.</summary>
    public void Poll()
    {
        foreach (var record in _render.Poll())
            Journal.Add(record);
        TrackParams();
        foreach (var log in _watchLogs)
            log.Poll();
        if (CodeUpdates.TryTake(out var types))
            ApplyCodeUpdate(types);
    }

    /// <summary>The host reloaded the palettes.</summary>
    public void PalettesReloaded(PaletteSource palettes) => Journal.Add(new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Applied, "调色板", $"{palettes.OpenName}, {palettes.ClosedName}", "重新烘焙调色板贴图"));

    /// <summary>The play session reloaded its input map file, or kept the old map because of <paramref name="error"/>.</summary>
    public void InputMapReloaded(string path, string? error)
    {
        if (error == null)
            Journal.Add(new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Applied, "输入映射", Journal.Relative(path), "已应用新映射") { FullPath = path });
        else
            Journal.Add(new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Failed, "输入映射", Journal.Relative(path), $"{error}（保留上一份映射）") { FullPath = path });
    }

    /// <summary>The game's UI reloaded a screen or the style, or kept the old one because of <paramref name="error"/>.</summary>
    public void UiReloaded(string path, string? error)
    {
        if (error == null)
            Journal.Add(new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Applied, "界面", Journal.Relative(path), "已应用新界面") { FullPath = path });
        else
            Journal.Add(new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Failed, "界面", Journal.Relative(path), $"{error}（保留上一版）") { FullPath = path });
    }

    private void TrackParams()
    {
        if (_params == null)
            return;
        var file = Journal.Relative(_params.Path);
        if (_params.Version != _paramsVersion)
            Journal.Add(new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Applied, "参数文件", file, "已应用新值") { FullPath = _params.Path });
        if (_params.ErrorVersion != _paramsErrorVersion)
            Journal.Add(new HotReloadRecord(HotReloadLayer.Data, HotReloadOutcome.Failed, "参数文件", file, $"{_params.LastError}（保留上一组值）") { FullPath = _params.Path });
        _paramsVersion = _params.Version;
        _paramsErrorVersion = _params.ErrorVersion;
    }

    private void ApplyCodeUpdate(HashSet<Type> types)
    {
        // Compiler-generated helpers (lambdas, state machines) come along; count the types a person wrote.
        var named = types.Where(type => !type.Name.Contains('<', StringComparison.Ordinal) && !type.FullName!.Contains('<', StringComparison.Ordinal)).Select(type => type.Name).Distinct().Order(StringComparer.Ordinal).ToList();
        var list = string.Join(", ", named.Take(4));
        if (named.Count > 4)
            list += $" 等 {named.Count} 个";
        foreach (var log in _watchLogs)
            log.Reset();
        Journal.Add(new HotReloadRecord(HotReloadLayer.Code, HotReloadOutcome.Applied, "类型", list.Length == 0 ? "(编译器生成)" : list, "已应用代码改动（方法体、新增成员）") { Count = Math.Max(named.Count, 1), Key = "code" });
        // Dispatch tables: passes run their Setup again, params go through the (possibly changed) Apply code again.
        var passes = _render.RebuildPasses(types);
        if (passes != null)
            Journal.Add(passes);
        if (_params != null)
            _applyParams(_params.Current);
        CodeUpdated?.Invoke();
    }

    /// <summary>--resume: fast-forwards the session through the replay written by the previous run.</summary>
    public void Resume(string path, PlaySession? session)
    {
        if (session == null)
        {
            Journal.Add(new HotReloadRecord(HotReloadLayer.Restart, HotReloadOutcome.Info, "重启", Journal.Relative(path), "已冷启动并恢复相机（没有 --play，不回放）"));
            return;
        }
        var start = Stopwatch.GetTimestamp();
        try
        {
            var replay = Replay.Parse(session.Game, File.ReadAllText(path));
            session.FastForward(replay);
            Journal.Add(new HotReloadRecord(HotReloadLayer.Restart, HotReloadOutcome.Info, "重启", Journal.Relative(path), $"已冷启动并回放到 tick {session.Tick}，用时 {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms") { FullPath = path });
        }
        catch (Exception e) when (e is IOException or FormatException or InvalidOperationException or ArgumentException)
        {
            Journal.Add(new HotReloadRecord(HotReloadLayer.Restart, HotReloadOutcome.Failed, "重启", Journal.Relative(path), $"回放失败，从头开始：{e.Message}") { Detail = e.ToString(), FullPath = path, Key = "resume" });
        }
    }

    /// <summary>
    /// 重启并回放. Writes the session replay (play mode) and asks for a restart with the current camera; returns true
    /// when this process should now exit. False (and a failed record) when the restart could not be arranged.
    /// </summary>
    public bool Restart(CameraPose camera, PlaySession? session)
    {
        string? replay = null;
        var tick = 0L;
        if (session != null)
        {
            replay = Path.Combine(_outDir, "hotreload", "resume.replay");
            tick = session.ExportResume(replay);
        }
        var arguments = RestartArguments(camera, replay);
        var target = replay == null ? "点击时的相机位置" : $"点击时的 tick {tick}";
        if (_control != null)
        {
            File.WriteAllText(_control, "restart\n" + string.Join('\n', arguments) + "\n");
            Journal.Add(new HotReloadRecord(HotReloadLayer.Restart, HotReloadOutcome.Info, "重启", replay == null ? "-" : Journal.Relative(replay), $"请 tools/watch.ps1 重新编译并重启，回到{target}"));
            return true;
        }
        if (_root == null)
        {
            Journal.Add(new HotReloadRecord(HotReloadLayer.Restart, HotReloadOutcome.Failed, "重启", "-", "找不到仓库根目录，无法重新编译") { Key = "restart" });
            return false;
        }
        var project = Path.Combine(_root, "testbed", "ZTestbed");
        var quoted = string.Join(' ', arguments.Select(Quote));
        var script = $"Wait-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; Set-Location -LiteralPath {Quote(Environment.CurrentDirectory)}; dotnet run --project {Quote(project)} -c Debug -- {quoted}; if ($LASTEXITCODE -ne 0) {{ Write-Host '重启失败，按回车关闭'; [void][Console]::ReadLine() }}";
        var info = new ProcessStartInfo("pwsh") { UseShellExecute = false };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-Command");
        info.ArgumentList.Add(script);
        try
        {
            Process.Start(info)?.Dispose();
        }
        catch (Win32Exception e)
        {
            Journal.Add(new HotReloadRecord(HotReloadLayer.Restart, HotReloadOutcome.Failed, "重启", "-", $"无法启动 pwsh：{e.Message}") { Key = "restart" });
            return false;
        }
        Journal.Add(new HotReloadRecord(HotReloadLayer.Restart, HotReloadOutcome.Info, "重启", replay == null ? "-" : Journal.Relative(replay), $"本进程退出后用 dotnet run 重新编译并启动，回到{target}"));
        return true;
    }

    /// <summary>Tells tools/watch.ps1 the window closed normally, so it stops dotnet watch.</summary>
    public void Quit()
    {
        if (_control != null && !File.Exists(_control))
            File.WriteAllText(_control, "quit\n");
    }

    /// <summary>This run's arguments without --cam/--cam-to/--resume, plus the current camera and the resume replay.</summary>
    private static List<string> RestartArguments(CameraPose camera, string? replay)
    {
        var original = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var arguments = new List<string>();
        for (var i = 0; i < original.Length; i++)
        {
            if (original[i] is "--cam" or "--cam-to" or "--resume")
            {
                i++;
                continue;
            }
            arguments.Add(original[i]);
        }
        float[] numbers = [camera.Position.X, camera.Position.Y, camera.Position.Z, camera.Yaw * MathUtil.RadToDeg, camera.Pitch * MathUtil.RadToDeg];
        arguments.Add("--cam");
        arguments.Add(string.Join(',', numbers.Select(number => number.ToString("0.####", CultureInfo.InvariantCulture))));
        if (replay == null)
            return arguments;
        arguments.Add("--resume");
        arguments.Add(replay);
        return arguments;
    }

    private static string Quote(string value) => $"'{value.Replace("'", "''")}'";
}
#endif
