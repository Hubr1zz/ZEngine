#if DEBUG
using System.Globalization;
using System.Text;

namespace ZEngine.Core.HotReload;

/// <summary>Lightning icon state (<c>引擎内表现设计.md</c> 第 9 条): gray, blue, orange, red.</summary>
public enum HotReloadStatus
{
    Idle,
    Applied,
    NeedsRestart,
    Failed,
}

/// <summary>
/// Every hot reload result of a window run (development builds only). Each record is appended to the log text
/// (<see cref="FileName"/> in the output folder, tab separated: time, layer, result, kind, file[:line[:column]],
/// summary; the full error follows on lines indented by four spaces) and echoed to the console as <c>hotreload: ...</c>.
/// Keeps the open failures and restart reasons that drive the icon: a failure stays until the same key applies again
/// (any layer 2 success clears all layer 2 failures and restart reasons, since dotnet watch rebuilt everything).
/// </summary>
public sealed class HotReloadJournal
{
    public const string FileName = "hotreload.log";

    /// <summary>The icon stays blue this long after a success.</summary>
    public static readonly TimeSpan AppliedFlash = TimeSpan.FromSeconds(1);

    private const int MaxRecords = 300;
    private const string Header = "# ZEngine 热重载日志。列：时间\t层\t结果(ok/failed/restart/info)\t类别\t文件[:行[:列]]\t说明；缩进四格的行是上一条的完整报错";

    private readonly TextWriter _console;
    private readonly string? _root;
    private readonly List<HotReloadRecord> _records = [];
    private readonly Dictionary<string, HotReloadRecord> _failures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HotReloadRecord> _restarts = new(StringComparer.Ordinal);
    private bool _logBroken;

    /// <param name="root">Repository root for <see cref="Relative"/>; null = paths stay absolute.</param>
    public HotReloadJournal(string logPath, TextWriter console, string? root)
    {
        LogPath = Path.GetFullPath(logPath);
        _console = console;
        _root = root;
    }

    public string LogPath { get; }

    /// <summary>Records of this run, oldest first (at most the last 300).</summary>
    public IReadOnlyList<HotReloadRecord> Records => _records;

    /// <summary>Incremented on every <see cref="Add"/>.</summary>
    public int Version { get; private set; }

    /// <summary>Latest success, for the toast.</summary>
    public HotReloadRecord? LastApplied { get; private set; }

    /// <summary>Open failures (one per key), oldest first.</summary>
    public IReadOnlyList<HotReloadRecord> Failures => [.. _failures.Values.OrderBy(record => record.Time)];

    /// <summary>Open "needs restart" reasons (one per key), oldest first.</summary>
    public IReadOnlyList<HotReloadRecord> RestartReasons => [.. _restarts.Values.OrderBy(record => record.Time)];

    public HotReloadStatus Status(DateTime now)
    {
        if (_failures.Count > 0)
            return HotReloadStatus.Failed;
        if (_restarts.Count > 0)
            return HotReloadStatus.NeedsRestart;
        if (LastApplied != null && now - LastApplied.Time < AppliedFlash)
            return HotReloadStatus.Applied;
        return HotReloadStatus.Idle;
    }

    /// <summary>Path relative to the repository root with forward slashes, or the full path outside it.</summary>
    public string Relative(string path)
    {
        var full = Path.GetFullPath(path);
        if (_root == null)
            return full.Replace('\\', '/');
        var relative = Path.GetRelativePath(_root, full);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return full.Replace('\\', '/');
        return relative.Replace('\\', '/');
    }

    public void Add(HotReloadRecord record)
    {
        _records.Add(record);
        if (_records.Count > MaxRecords)
            _records.RemoveAt(0);
        Version++;
        Track(record);
        _console.WriteLine($"hotreload: L{(int)record.Layer} {record.OutcomeText} {record.Kind} {record.Location} - {record.Summary}");
        Append(record);
    }

    private void Track(HotReloadRecord record)
    {
        switch (record.Outcome)
        {
            case HotReloadOutcome.Applied:
                LastApplied = record;
                _failures.Remove(record.Key);
                _restarts.Remove(record.Key);
                if (record.Layer == HotReloadLayer.Code)
                    ClearLayer(HotReloadLayer.Code);
                break;
            case HotReloadOutcome.Failed:
                _failures[record.Key] = record;
                break;
            case HotReloadOutcome.NeedsRestart:
                _restarts[record.Key] = record;
                break;
        }
    }

    private void ClearLayer(HotReloadLayer layer)
    {
        foreach (var key in _failures.Where(pair => pair.Value.Layer == layer).Select(pair => pair.Key).ToArray())
            _failures.Remove(key);
        foreach (var key in _restarts.Where(pair => pair.Value.Layer == layer).Select(pair => pair.Key).ToArray())
            _restarts.Remove(key);
    }

    /// <summary>The log line(s) of a record: one tab-separated line plus the detail indented by four spaces.</summary>
    public static string Format(HotReloadRecord record)
    {
        var text = new StringBuilder();
        text.Append(record.Time.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append('\t');
        text.Append('L').Append((int)record.Layer).Append('\t');
        text.Append(record.OutcomeText).Append('\t');
        text.Append(record.Kind).Append('\t');
        text.Append(record.Location).Append('\t');
        text.Append(OneLine(record.Summary)).Append('\n');
        if (string.IsNullOrWhiteSpace(record.Detail))
            return text.ToString();
        foreach (var line in record.Detail.Replace("\r", "").Split('\n'))
        {
            if (line.Trim().Length > 0)
                text.Append("    ").Append(line.TrimEnd()).Append('\n');
        }
        return text.ToString();
    }

    private static string OneLine(string text) => text.Replace("\r", "").Replace('\n', ' ').Replace('\t', ' ');

    private void Append(HotReloadRecord record)
    {
        if (_logBroken)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            var text = Format(record);
            if (!File.Exists(LogPath))
                text = Header + "\n" + text;
            File.AppendAllText(LogPath, text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logBroken = true;
            _console.WriteLine($"hotreload: log not written ({LogPath}: {e.Message}); further records stay in memory");
        }
    }
}
#endif
