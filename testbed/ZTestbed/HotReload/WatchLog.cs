#if DEBUG
using System.Text;
using System.Text.RegularExpressions;
using ZEngine.Core.HotReload;

namespace ZTestbed;

/// <summary>
/// Reads the dotnet watch output that <c>tools/watch.ps1</c> copies into a file (environment variable
/// <see cref="HotReloadHost.WatchLogVariable"/>) and turns what the app cannot see itself into journal records:
/// rude edits (<c>error ENC####</c>: needs a restart, with the reason) and C# compile errors (<c>error CS####</c>).
/// Successes come from <see cref="CodeUpdates"/> instead. The same diagnostic is reported once until the next success.
/// </summary>
internal sealed partial class WatchLog
{
    private readonly string _path;
    private readonly HotReloadJournal _journal;
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private readonly StringBuilder _partial = new();
    private long _position;

    public WatchLog(string path, HotReloadJournal journal)
    {
        _path = path;
        _journal = journal;
        // Start at the current end: output before this process started belongs to an earlier run.
        _position = File.Exists(path) ? new FileInfo(path).Length : 0;
    }

    /// <summary>Forget reported diagnostics (a code update applied, so earlier errors are gone).</summary>
    public void Reset() => _reported.Clear();

    public void Poll()
    {
        foreach (var line in NewLines())
            Parse(line);
    }

    private IEnumerable<string> NewLines()
    {
        if (!File.Exists(_path))
            return [];
        string text;
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < _position)
                _position = 0; // the launcher started a new log
            if (stream.Length == _position)
                return [];
            stream.Position = _position;
            var bytes = new byte[stream.Length - _position];
            stream.ReadExactly(bytes);
            _position = stream.Length;
            text = Encoding.UTF8.GetString(bytes);
        }
        catch (IOException)
        {
            return [];
        }
        _partial.Append(text.Replace("\r", ""));
        var all = _partial.ToString();
        var end = all.LastIndexOf('\n');
        if (end < 0)
            return [];
        _partial.Clear().Append(all[(end + 1)..]);
        return all[..end].Split('\n');
    }

    private void Parse(string line)
    {
        var match = Diagnostic().Match(line);
        if (!match.Success)
            return;
        var path = match.Groups["path"].Value.Trim();
        var code = match.Groups["code"].Value;
        var lineNumber = int.Parse(match.Groups["line"].Value);
        var message = TrailingProject().Replace(match.Groups["message"].Value, "").Trim();
        var signature = $"{path}({lineNumber}):{code}";
        if (!_reported.Add(signature))
            return;
        var rude = code.StartsWith("ENC", StringComparison.Ordinal);
        var outcome = rude ? HotReloadOutcome.NeedsRestart : HotReloadOutcome.Failed;
        var kind = rude ? "代码" : "编译";
        var summary = rude ? $"{code}：{message}（无法热应用）" : $"{code}：{message}（继续运行上一个可用版本）";
        _journal.Add(new HotReloadRecord(HotReloadLayer.Code, outcome, kind, _journal.Relative(path), summary)
        {
            Line = lineNumber,
            Column = int.Parse(match.Groups["column"].Value),
            Detail = line.Trim(),
            FullPath = path,
            Key = signature,
        });
    }

    [GeneratedRegex(@"(?<path>[A-Za-z]:[\\/][^()\r\n]+?)\((?<line>\d+),(?<column>\d+)\): error (?<code>(?:ENC|CS)\d+): (?<message>.+)$")]
    private static partial Regex Diagnostic();

    [GeneratedRegex(@"\s*\[[^\]]+\.csproj\]\s*$")]
    private static partial Regex TrailingProject();
}
#endif
