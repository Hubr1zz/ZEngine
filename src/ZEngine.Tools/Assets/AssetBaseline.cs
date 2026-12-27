namespace ZEngine.Tools.Assets;

/// <summary>
/// The findings of <see cref="AssetCheck"/> that were there when the check became part of <c>tools/check.ps1</c>
/// (<see cref="DefaultPath"/>): one line per finding, as the check prints it. A file may keep as many findings of a rule
/// as it has lines here; the message is not compared, so re-exporting a model does not make its old finding a new one.
/// </summary>
public sealed class AssetBaseline
{
    /// <summary>The baseline of the repository, relative to its root.</summary>
    public const string DefaultPath = "tools/asset-baseline.txt";

    private const string Separator = ": ";
    private const char Comment = '#';

    private readonly Dictionary<(string Path, string Rule), int> _known = [];

    /// <summary>How many findings the baseline lists.</summary>
    public int Count => _known.Values.Sum();

    /// <summary>The line of a finding, in the baseline and in what the check prints.</summary>
    public static string Line(AssetFinding finding) => $"{finding.Path}{Separator}{finding.Rule}{Separator}{finding.Message}";

    /// <summary>The text of a baseline that lists exactly <paramref name="findings"/>.</summary>
    public static string Write(IEnumerable<AssetFinding> findings)
    {
        var lines = findings.Select(Line).Prepend($"{Comment} Findings of `ZTestbed assets check` that are known (docs/素材规范.md, section 8). Remove a line when it is fixed; never add one by hand.");
        return string.Join('\n', lines) + "\n";
    }

    /// <summary>Reads baseline text; throws <see cref="FormatException"/> naming <paramref name="path"/> and the line that is not <c>path: rule: message</c>.</summary>
    public static AssetBaseline Parse(string text, string path)
    {
        var baseline = new AssetBaseline();
        var number = 0;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == Comment)
                continue;
            var parts = line.Split(Separator, 3);
            if (parts.Length < 2)
                throw new FormatException($"{path}: line {number}: expected 'path{Separator}rule{Separator}message'");
            var key = (parts[0], parts[1]);
            baseline._known[key] = baseline._known.GetValueOrDefault(key) + 1;
        }
        return baseline;
    }

    public static AssetBaseline Load(string path) => Parse(File.ReadAllText(path), path);

    /// <summary>The findings that the baseline does not list: for each file and rule, those past the number of its lines.</summary>
    public IReadOnlyList<AssetFinding> New(IEnumerable<AssetFinding> findings)
    {
        var seen = new Dictionary<(string, string), int>();
        var result = new List<AssetFinding>();
        foreach (var finding in findings)
        {
            var key = (finding.Path, finding.Rule);
            var count = seen[key] = seen.GetValueOrDefault(key) + 1;
            if (count > _known.GetValueOrDefault(key))
                result.Add(finding);
        }
        return result;
    }

    /// <summary>What the baseline lists and <paramref name="findings"/> no longer has, as <c>path: rule</c> with the number of lines to remove.</summary>
    public IReadOnlyList<string> Gone(IEnumerable<AssetFinding> findings)
    {
        var found = findings.GroupBy(finding => (finding.Path, finding.Rule)).ToDictionary(group => group.Key, group => group.Count());
        return [.. _known.Where(pair => pair.Value > found.GetValueOrDefault(pair.Key)).OrderBy(pair => pair.Key.Path, StringComparer.Ordinal).ThenBy(pair => pair.Key.Rule, StringComparer.Ordinal).Select(pair => $"{pair.Key.Path}{Separator}{pair.Key.Rule} ({pair.Value - found.GetValueOrDefault(pair.Key)})")];
    }
}
