using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ZCompare;

/// <summary>
/// Compares the work tree's pictures of the manifest scenes with pictures rendered by a trunk commit and collects the
/// text changes a human must review. Exit codes (the same four results as tools/check.ps1): 0 pass, 1 fail, 2 needs
/// human review (review.html written), 3 the check itself could not run.
/// </summary>
internal static class Program
{
    public const int Pass = 0;
    public const int Fail = 1;
    public const int Review = 2;
    public const int Error = 3;

    private const string Usage = """
        ZCompare --out <dir> [--ref <commit>] [--trunk master] [--cache <dir>] [--approved <fingerprint>]
          --ref    reference commit (default: the merge base of HEAD and the trunk; the gate passes the trunk tip)
          --cache  reference picture cache (default: $ZENGINE_REF_CACHE, else <git common dir>/zengine-cache/visual-ref)
          --approved  fingerprint of an earlier review page: result.json says whether that approval still holds
        """;

    private static readonly string[] _resultNames = ["pass", "fail", "review", "error"];

    /// <summary>A failure outranks review items; anything a human must see keeps the check from passing.</summary>
    internal static int Outcome(int failures, int reviewItems)
    {
        if (failures > 0)
            return Fail;
        if (reviewItems > 0)
            return Review;
        return Pass;
    }

    private static int Main(string[] args)
    {
        var options = new Dictionary<string, string> { ["--trunk"] = "master" };
        for (var i = 0; i < args.Length; i += 2)
        {
            if (args[i] is not ("--out" or "--ref" or "--trunk" or "--cache" or "--approved") || i + 1 >= args.Length)
            {
                Console.WriteLine($"compare: error: bad argument '{args[i]}'\n{Usage}");
                return Error;
            }
            options[args[i]] = args[i + 1];
        }
        if (!options.TryGetValue("--out", out var outDirectory))
        {
            Console.WriteLine($"compare: error: --out is required\n{Usage}");
            return Error;
        }
        var run = new CompareRun(Path.GetFullPath(outDirectory), options["--trunk"], options.GetValueOrDefault("--ref"), options.GetValueOrDefault("--cache"), options.GetValueOrDefault("--approved"));
        return run.Execute();
    }

    private sealed class CompareRun(string outDirectory, string trunk, string? referenceRevision, string? cacheOption, string? approved)
    {
        private readonly Stopwatch _timer = Stopwatch.StartNew();
        private readonly StringBuilder _log = new();
        private readonly List<ReviewItem> _items = [];
        private readonly List<SceneResult> _scenes = [];
        private readonly List<string> _failures = [];
        private string _referenceCommit = "";
        private string _cacheDirectory = "";
        private string _branch = "";
        private GpuIdentity? _gpu;
        private ApprovalResult? _approval;

        public int Execute()
        {
            // only ever clear a folder this tool wrote: result.json of the last run is the proof
            Directory.CreateDirectory(outDirectory);
            if (Directory.EnumerateFileSystemEntries(outDirectory).Any() && !File.Exists(Path.Combine(outDirectory, "result.json")))
            {
                Console.WriteLine($"compare: error: {outDirectory} is not empty and not an earlier output of this tool; pass another --out");
                return Error;
            }
            foreach (var stale in new[] { "review.html", "log.txt" })
                File.Delete(Path.Combine(outDirectory, stale));
            var scenesDirectory = Path.Combine(outDirectory, "scenes");
            if (Directory.Exists(scenesDirectory))
                Directory.Delete(scenesDirectory, true);

            var code = Error;
            var error = "";
            try
            {
                Compare();
                code = Outcome(_failures.Count, _items.Count);
            }
            catch (CheckErrorException e)
            {
                error = e.Message;
            }
            catch (Exception e)
            {
                error = e.ToString();
            }

            var fingerprint = ReviewItem.Fingerprint(_items);
            string? page = null;
            if (_items.Count > 0 && _gpu != null)
            {
                page = Path.Combine(outDirectory, "review.html");
                File.WriteAllText(page, ReviewPage.Render(new ReviewPageInput(_branch, trunk, _referenceCommit, _gpu, fingerprint, _cacheDirectory, _items, _scenes)));
                var pictures = _scenes.Where(scene => scene.CurrentPicture != null).ToDictionary(scene => scene.Name, scene => Path.Combine(outDirectory, scene.CurrentPicture!));
                var store = new ReviewStore(_cacheDirectory);
                store.Save(fingerprint, _items, pictures);
                if (approved != null)
                    _approval = store.Check(approved, _items, pictures);
            }
            WriteResult(code, error, fingerprint, page);
            File.WriteAllText(Path.Combine(outDirectory, "log.txt"), _log.ToString());
            Print(code, error, fingerprint, page);
            return code;
        }

        private void Compare()
        {
            var root = FindRoot() ?? throw new CheckErrorException("ZEngine.slnx not found above the executable or the working directory");
            var git = new Git(root);
            _branch = git.BranchName();

            var manifestPath = Path.Combine(root, SceneManifest.RelativePath);
            if (!File.Exists(manifestPath))
            {
                _failures.Add($"scene manifest {SceneManifest.RelativePath} is missing");
                return;
            }
            if (!SceneManifest.TryParse(File.ReadAllText(manifestPath), out var manifest, out var parseError))
            {
                _failures.Add($"{SceneManifest.RelativePath}: {parseError}");
                return;
            }

            var revision = referenceRevision ?? git.MergeBase("HEAD", trunk) ?? throw new CheckErrorException($"no merge base of HEAD and '{trunk}' (pass --ref)");
            _referenceCommit = git.ResolveCommit(revision) ?? throw new CheckErrorException($"reference '{revision}' is not a commit");
            SceneManifest? reference = null;
            var referenceText = git.Show(_referenceCommit, SceneManifest.RelativePath);
            if (referenceText != null && !SceneManifest.TryParse(referenceText, out reference, out parseError))
                throw new CheckErrorException($"{SceneManifest.RelativePath} at {_referenceCommit[..8]} does not parse: {parseError}");

            CollectTextChanges(git, root, reference, manifest);

            _gpu = GpuIdentity.Query();
            _cacheDirectory = cacheOption ?? Environment.GetEnvironmentVariable("ZENGINE_REF_CACHE") ?? "";
            if (_cacheDirectory.Length == 0)
                _cacheDirectory = Path.Combine(git.CommonDirectory(), "zengine-cache", "visual-ref");
            _cacheDirectory = Path.GetFullPath(_cacheDirectory);
            var cache = new ReferenceCache(_cacheDirectory, _gpu, git, root, _log);
            string? referenceDirectory = null;
            if (reference is { Scenes.Count: > 0 })
            {
                referenceDirectory = cache.Ensure(_referenceCommit, reference, out var rendered);
                _log.Append($"reference pictures of {_referenceCommit}: {referenceDirectory} ({(rendered ? "rendered now" : "from cache")})\n");
            }

            var testbed = ReferenceCache.FindTestbed(root) ?? throw new CheckErrorException("ZTestbed.exe is not built (run tools/check.ps1, or dotnet build ZEngine.slnx)");
            foreach (var scene in manifest.Scenes)
                RenderAndCompare(root, testbed, scene, manifest, reference, referenceDirectory);
            foreach (var old in reference?.Scenes ?? [])
            {
                if (manifest.Find(old.Name) != null)
                    continue;
                var removed = new SceneResult { Name = old.Name, Status = SceneResult.Removed };
                removed.ReferencePicture = CopyReference(referenceDirectory!, old.Name);
                _scenes.Add(removed);
            }
        }

        private void CollectTextChanges(Git git, string root, SceneManifest? reference, SceneManifest manifest)
        {
            if (reference != null)
            {
                _items.AddRange(TextReview.ManifestChanges(reference, manifest));
                foreach (var old in reference.Scenes)
                {
                    var scene = manifest.Find(old.Name);
                    if (scene == null)
                        continue;
                    var changed = git.ChangedPaths(_referenceCommit, old.ContentPaths.Concat(scene.ContentPaths).Distinct());
                    if (changed.Count > 0)
                        _items.Add(TextReview.ContentChanged(old.Name, changed));
                }
            }
            foreach (var path in git.FilesContaining(_referenceCommit, ZEngine.Core.ParamFile.TunedMarker, "*.params", "*.scene", "*.prefab", "*.world"))
            {
                var file = Path.Combine(root, path);
                _items.AddRange(TextReview.TunedChanges(path, git.Show(_referenceCommit, path) ?? "", File.Exists(file) ? File.ReadAllText(file) : null));
            }
        }

        private void RenderAndCompare(string root, string testbed, SceneSpec scene, SceneManifest manifest, SceneManifest? reference, string? referenceDirectory)
        {
            var result = new SceneResult { Name = scene.Name, Status = SceneResult.Failed };
            _scenes.Add(result);
            result.Notes.AddRange(_items.Where(item => item.Kind == ReviewItem.SceneChanged && item.Subject == scene.Name).Select(item => item.Detail));

            var currentDirectory = Path.Combine(outDirectory, "scenes", scene.Name, "current");
            var arguments = scene.TestbedArguments(currentDirectory);
            var run = Runner.Run(testbed, arguments, root, ReferenceCache.RenderTimeout);
            _log.Append($"## render of {scene.Name}\n{run.Output}\n");
            if (run.TimedOut)
                throw new CheckErrorException($"rendering scene '{scene.Name}' timed out after {ReferenceCache.RenderTimeout.TotalMinutes:F0} min");
            if (run.Output.Contains("no GPU adapter available", StringComparison.Ordinal))
                throw new CheckErrorException("no GPU adapter available");
            var frame = Path.Combine(currentDirectory, "frame.png");
            if (run.ExitCode != 0 || !File.Exists(frame))
            {
                _failures.Add($"scene '{scene.Name}': ZTestbed exited with {run.ExitCode}{(File.Exists(frame) ? "" : ", no frame.png")}\n  rerun: \"{testbed}\" {string.Join(' ', arguments)}\n{Indent(ReferenceCache.Tail(run.Output, 12))}");
                return;
            }
            var current = Picture.Load(frame);
            result.CurrentPicture = $"scenes/{scene.Name}/current/frame.png";
            result.Tolerance = manifest.ToleranceFor(scene);

            var old = reference?.Find(scene.Name);
            if (old == null)
            {
                result.Status = SceneResult.New;
                _items.Add(new ReviewItem(ReviewItem.SceneNew, scene.Name, $"新增场景，{trunk} 上没有参照图", current.PixelHash(), result.Tolerance));
                return;
            }
            result.Tolerance = Tolerance.Stricter(reference!.ToleranceFor(old), result.Tolerance);
            result.ReferencePicture = CopyReference(referenceDirectory!, scene.Name);
            result.Diff = ImageDiff.Compare(Picture.Load(Path.Combine(outDirectory, result.ReferencePicture)), current, result.Tolerance.Channel, out var diff);
            if (diff != null && result.Diff.DifferingPixels > 0)
            {
                result.DiffPicture = $"scenes/{scene.Name}/diff.png";
                ImageDiff.Save(diff, Path.Combine(outDirectory, result.DiffPicture));
            }
            if (result.Diff.Within(result.Tolerance))
            {
                result.Status = SceneResult.Same;
                return;
            }
            result.Status = SceneResult.Differs;
            var detail = result.Diff.SameSize ? $"差异像素 {TextReview.Percent(result.Diff.Fraction)}（容差 {TextReview.Percent(result.Tolerance.Pixels)}），单通道最大偏差 {result.Diff.MaxDelta}" : "图片尺寸与参照不同";
            _items.Add(new ReviewItem(ReviewItem.PictureDiffers, scene.Name, detail, current.PixelHash(), result.Tolerance));
        }

        private string CopyReference(string referenceDirectory, string scene)
        {
            var relative = $"scenes/{scene}/reference.png";
            var target = Path.Combine(outDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(ReferenceCache.PicturePath(referenceDirectory, scene), target, true);
            return relative;
        }

        private void WriteResult(int code, string error, string fingerprint, string? page)
        {
            using var stream = File.Create(Path.Combine(outDirectory, "result.json"));
            using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            json.WriteStartObject();
            json.WriteString("result", _resultNames[code]);
            json.WriteNumber("exit_code", code);
            json.WriteString("branch", _branch);
            json.WriteString("trunk", trunk);
            json.WriteString("reference_commit", _referenceCommit);
            json.WriteString("fingerprint", _items.Count > 0 ? fingerprint : "");
            json.WriteString("review_page", page ?? "");
            json.WriteBoolean("approval_holds", _approval is { Holds: true });
            json.WriteString("approval_reason", _approval?.Reason ?? "");
            json.WriteString("cache", _cacheDirectory);
            json.WriteString("error", error);
            if (_gpu != null)
            {
                json.WriteStartObject("gpu");
                json.WriteString("name", _gpu.Name);
                json.WriteString("backend", _gpu.Backend);
                json.WriteString("driver", _gpu.Driver);
                json.WriteEndObject();
            }
            json.WriteStartArray("scenes");
            foreach (var scene in _scenes)
            {
                json.WriteStartObject();
                json.WriteString("name", scene.Name);
                json.WriteString("status", scene.Status);
                json.WriteNumber("tolerance_channel", scene.Tolerance.Channel);
                json.WriteNumber("tolerance_pixels", scene.Tolerance.Pixels);
                if (scene.Diff is { } diff)
                {
                    json.WriteBoolean("same_size", diff.SameSize);
                    json.WriteNumber("differing_fraction", diff.Fraction);
                    json.WriteNumber("differing_pixels", diff.DifferingPixels);
                    json.WriteNumber("max_delta", diff.MaxDelta);
                    json.WriteNumber("mean_delta", Math.Round(diff.MeanDelta, 6));
                    json.WriteStartArray("box");
                    foreach (var value in new[] { diff.BoxX, diff.BoxY, diff.BoxWidth, diff.BoxHeight })
                        json.WriteNumberValue(value);
                    json.WriteEndArray();
                }
                json.WriteString("current", scene.CurrentPicture ?? "");
                json.WriteString("reference", scene.ReferencePicture ?? "");
                json.WriteString("diff", scene.DiffPicture ?? "");
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteStartArray("review_items");
            foreach (var item in _items)
            {
                json.WriteStartObject();
                json.WriteString("kind", item.Kind);
                json.WriteString("subject", item.Subject);
                json.WriteString("detail", item.Detail);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteStartArray("failures");
            foreach (var failure in _failures)
                json.WriteStringValue(failure);
            json.WriteEndArray();
            json.WriteEndObject();
        }

        /// <summary>One line on pass; otherwise a summary line and the items (at most 20 lines each, 60 in total).</summary>
        private void Print(int code, string error, string fingerprint, string? page)
        {
            var seconds = _timer.Elapsed.TotalSeconds;
            var reference = _referenceCommit.Length >= 8 ? _referenceCommit[..8] : "?";
            if (code == Pass)
            {
                Console.WriteLine($"compare: pass ({_scenes.Count} scene(s) against {reference}, {seconds:F1}s)");
                return;
            }
            var lines = new List<string>();
            if (code == Error)
                lines.Add($"compare: error: {error}");
            if (code == Fail)
                lines.Add($"compare: fail ({_failures.Count} failure(s), {seconds:F1}s)");
            foreach (var failure in _failures)
                lines.AddRange(failure.Split('\n').Take(20));
            if (_items.Count > 0)
            {
                lines.Add($"compare: needs review ({_items.Count} item(s) against {reference}, fingerprint {fingerprint}, {seconds:F1}s)");
                lines.AddRange(_items.Select(item => $"  {item.Kind}: {item.Subject}: {item.Detail}"));
                if (page != null)
                    lines.Add($"  review page: {page}");
            }
            const int limit = 60;
            foreach (var line in lines.Take(limit))
                Console.WriteLine(line);
            if (lines.Count > limit)
                Console.WriteLine($"  ... {lines.Count - limit} more line(s); full result: {Path.Combine(outDirectory, "result.json")}");
        }

        private static string Indent(string text) => string.Join('\n', text.Split('\n').Select(line => "  " + line));

        private static string? FindRoot() => FindUp(AppContext.BaseDirectory) ?? FindUp(Environment.CurrentDirectory);

        private static string? FindUp(string start)
        {
            for (var directory = new DirectoryInfo(start); directory != null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "ZEngine.slnx")))
                    return directory.FullName;
            }
            return null;
        }
    }
}
