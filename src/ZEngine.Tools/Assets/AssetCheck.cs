using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using ZEngine.Core;

namespace ZEngine.Tools.Assets;

/// <summary>One thing about one file that is not as <c>docs/素材规范.md</c> says. <paramref name="Rule"/> is a rule id of <see cref="AssetCheck"/>, <paramref name="Path"/> is relative to the repository.</summary>
public readonly record struct AssetFinding(string Rule, string Path, string Message);

/// <summary>What a check found, and how many files it looked at.</summary>
public sealed record AssetReport(int Files, IReadOnlyList<AssetFinding> Findings);

/// <summary>
/// Checks models (<c>.glb</c>), textures (<c>.png</c>) and sounds (<c>.flac</c>, <c>.sound</c>) against the numbers of an
/// <see cref="AssetSpec"/>: <c>ZTestbed assets check</c>. Only reads; loudness is not measured here (the audio pipeline sets it).
/// </summary>
public sealed partial class AssetCheck
{
    public const string NameRule = "name";
    public const string MaterialRule = "model.material";
    public const string OriginRule = "model.origin";
    public const string TrianglesRule = "model.triangles";
    public const string LodRule = "model.lod";
    public const string TexelRule = "model.texel";
    public const string TextureRule = "texture.size";
    public const string AudioFormatRule = "audio.format";
    public const string AudioChannelsRule = "audio.channels";
    public const string AudioOrphanRule = "audio.orphan";
    public const string AudioMissingRule = "audio.missing";
    public const string AudioLoopRule = "audio.loop";
    public const string UnreadableRule = "unreadable";

    private const string SoundExtension = ".sound";
    private const string FlacExtension = ".flac";
    private const string GeneratedPrefix = "gen:";
    private const string NoAttenuation = "none";

    private static readonly string[] _otherAudio = [".wav", ".ogg", ".mp3"];
    private static readonly byte[] _pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly string _root;
    private readonly AssetSpec _spec;
    private readonly List<AssetFinding> _findings = [];
    private readonly Dictionary<string, HashSet<string>> _played = new(StringComparer.OrdinalIgnoreCase);

    private AssetCheck(string root, AssetSpec spec)
    {
        _root = root;
        _spec = spec;
    }

    /// <summary>Lower snake_case: what a file stem and a material name must be.</summary>
    [GeneratedRegex("^[a-z][a-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex GoodName();

    /// <summary>Checks the files and the folders (with all below them) of <paramref name="paths"/>; findings are in the order of their paths.</summary>
    public static AssetReport Run(string root, IEnumerable<string> paths, AssetSpec spec)
    {
        var check = new AssetCheck(root, spec);
        var files = paths.SelectMany(check.FilesOf).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        var count = 0;
        foreach (var file in files)
        {
            if (check.CheckFile(file))
                count++;
        }
        return new AssetReport(count, check._findings);
    }

    private IEnumerable<string> FilesOf(string path)
    {
        if (!Directory.Exists(path))
            return [path];
        return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Where(file => !Folders(Path.GetRelativePath(path, file)).Any(_spec.SkipFolders.Contains));
    }

    private static string[] Folders(string path) => path.Replace('\\', '/').Split('/')[..^1];

    /// <summary>False for a file that is none of the kinds this check knows.</summary>
    private bool CheckFile(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        try
        {
            switch (extension)
            {
                case ".glb":
                    CheckModel(path);
                    break;
                case ".png" when Folders(Relative(path)).Any(_spec.TextureFolders.Contains):
                    CheckTexture(path);
                    break;
                case FlacExtension:
                    CheckFlac(path);
                    break;
                case SoundExtension:
                    CheckSound(path);
                    break;
                case var other when _otherAudio.Contains(other):
                    Add(AudioFormatRule, path, $"sounds are checked in as {FlacExtension}, not {other}");
                    break;
                default:
                    return false;
            }
        }
        catch (Exception e) when (e is FormatException or IOException)
        {
            Add(UnreadableRule, path, e.Message);
            return true;
        }
        if (!GoodName().IsMatch(Path.GetFileNameWithoutExtension(path)))
            Add(NameRule, path, $"file name '{Path.GetFileNameWithoutExtension(path)}' is not lower snake_case");
        return true;
    }

    private string Relative(string path) => Path.GetRelativePath(_root, path).Replace('\\', '/');

    private void Add(string rule, string path, string message) => _findings.Add(new AssetFinding(rule, Relative(path), message));

    private static string Text(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private void CheckModel(string path)
    {
        var model = ModelFacts.Read(path);
        var isLevel = _spec.LevelFiles.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        if (!isLevel)
            CheckMaterials(path, model);
        // an image in a file of its own is checked as that file
        foreach (var image in model.Images.Where(image => !image.IsFile))
            CheckSize(path, $"image '{image.Name}'", image.Width, image.Height);
        var finest = model.Parts.Where(part => part.Level <= 0 && part.Triangles > 0).ToArray();
        if (finest.Length == 0)
            return;
        CheckOrigin(path, finest);
        var triangles = finest.Sum(part => part.Triangles);
        if (triangles > _spec.TrianglesMax && !isLevel)
            Add(TrianglesRule, path, $"{triangles} triangles at the finest level, more than {_spec.TrianglesMax}");
        CheckLevels(path, model, triangles, isLevel);
        foreach (var surface in model.Surfaces)
        {
            if (surface.PixelsPerMeter is { } density && (density < _spec.TexelMin || density > _spec.TexelMax))
                Add(TexelRule, path, $"material '{surface.Material}': {density:0} pixels per meter, outside {Text(_spec.TexelMin)}..{Text(_spec.TexelMax)}");
        }
    }

    private void CheckMaterials(string path, ModelFacts model)
    {
        foreach (var material in model.Materials.Where(name => !GoodName().IsMatch(name)).Distinct(StringComparer.Ordinal))
            Add(MaterialRule, path, $"material name '{material}' is not lower snake_case");
    }

    private void CheckOrigin(string path, ModelPart[] finest)
    {
        var min = finest.Aggregate(new Vector3(float.PositiveInfinity), (value, part) => Vector3.Min(value, part.Min));
        var max = finest.Aggregate(new Vector3(float.NegativeInfinity), (value, part) => Vector3.Max(value, part.Max));
        var margin = new Vector3(_spec.OriginMargin);
        if (Vector3.Clamp(Vector3.Zero, min - margin, max + margin) == Vector3.Zero)
            return;
        Add(OriginRule, path, $"the origin is outside the model: x {Text(min.X)}..{Text(max.X)}, y {Text(min.Y)}..{Text(max.Y)}, z {Text(min.Z)}..{Text(max.Z)}");
    }

    private void CheckLevels(string path, ModelFacts model, int triangles, bool isLevel)
    {
        var levels = model.Parts.Where(part => part.Level > 0).GroupBy(part => part.Level).OrderBy(group => group.Key).Select(group => (Level: group.Key, Triangles: group.Sum(part => part.Triangles))).ToArray();
        var previous = triangles;
        foreach (var (level, count) in levels)
        {
            if (count >= previous)
                Add(LodRule, path, $"level {level} has {count} triangles, not fewer than the level before it ({previous})");
            previous = count;
        }
        var needed = _spec.LodLevels.LastOrDefault(pair => triangles >= pair.Triangles).Levels;
        if (!isLevel && levels.Length + 1 < needed)
            Add(LodRule, path, $"{triangles} triangles in {levels.Length + 1} level(s) of detail, needs {needed} (nodes X_LOD0, X_LOD1, ..)");
    }

    private void CheckTexture(string path)
    {
        using var stream = File.OpenRead(path);
        var header = new byte[24];
        if (stream.ReadAtLeast(header, header.Length, false) < header.Length || !header.AsSpan(0, 8).SequenceEqual(_pngSignature))
            throw new FormatException("not a PNG file");
        CheckSize(path, "the picture", BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20)));
    }

    /// <summary>A size of 0 is one the reader could not tell: nothing to check.</summary>
    private void CheckSize(string path, string what, int width, int height)
    {
        if (Math.Max(width, height) > _spec.TextureSideMax)
            Add(TextureRule, path, $"{what} is {width}x{height}, a side is longer than {_spec.TextureSideMax}");
        if (width % _spec.TextureSideMultiple != 0 || height % _spec.TextureSideMultiple != 0)
            Add(TextureRule, path, $"{what} is {width}x{height}, a side is not a multiple of {_spec.TextureSideMultiple}");
    }

    private void CheckFlac(string path)
    {
        var flac = FlacInfo.Read(path);
        if (flac.SampleRate != _spec.AudioSampleRate || flac.Bits != _spec.AudioBits)
            Add(AudioFormatRule, path, $"{flac.SampleRate} Hz, {flac.Bits} bit; expected {_spec.AudioSampleRate} Hz, {_spec.AudioBits} bit");
        if (!PlayedIn(Path.GetDirectoryName(path)!).Contains(Path.GetFileName(path)))
            Add(AudioOrphanRule, path, $"no {SoundExtension} file beside it plays this file");
    }

    /// <summary>The audio files that the <c>.sound</c> files of a folder name.</summary>
    private HashSet<string> PlayedIn(string folder)
    {
        if (_played.TryGetValue(folder, out var played))
            return played;
        played = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sound in Directory.EnumerateFiles(folder, "*" + SoundExtension))
        {
            // A .sound that cannot be parsed is reported when the check reaches it.
            if (ParamFile.TryParse(File.ReadAllText(sound), out var file, out _) && file.TryGetString("file", out var name))
                played.Add(name);
        }
        _played.Add(folder, played);
        return played;
    }

    private void CheckSound(string path)
    {
        var file = ParamFile.Load(path);
        if (!file.TryGetString("file", out var name) || name.StartsWith(GeneratedPrefix, StringComparison.Ordinal))
            return;
        var audio = Path.Combine(Path.GetDirectoryName(path)!, name);
        if (!File.Exists(audio))
        {
            Add(AudioMissingRule, path, $"line {file.LineOf("file")}: plays '{name}', which is not beside it");
            return;
        }
        if (!audio.EndsWith(FlacExtension, StringComparison.OrdinalIgnoreCase))
            return;
        var flac = FlacInfo.Read(audio);
        var hasAttenuation = file.TryGetString("attenuation", out var attenuation);
        var isPlaced = hasAttenuation && attenuation != NoAttenuation;
        if (hasAttenuation)
        {
            var channels = isPlaced ? _spec.AudioChannelsPlaced : _spec.AudioChannelsAmbient;
            if (flac.Channels != channels)
                Add(AudioChannelsRule, path, $"line {file.LineOf("attenuation")}: attenuation {attenuation} plays '{name}' with {flac.Channels} channel(s), expected {channels}");
        }
        if (file.GetFloat("loop", 0f) == 0f)
            return;
        var seconds = flac.Seconds;
        var shortest = isPlaced ? _spec.LoopSecondsPlaced : _spec.LoopSecondsAmbient;
        if (seconds > 0f && seconds < shortest)
            Add(AudioLoopRule, path, $"loops '{name}' of {Text(seconds)} s, shorter than {Text(shortest)} s");
    }
}
