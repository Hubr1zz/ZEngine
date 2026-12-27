using System.Globalization;
using ZEngine.Core;

namespace ZEngine.Tools.Assets;

/// <summary>
/// The numbers of <c>docs/素材规范.md</c> that <see cref="AssetCheck"/> checks, read from <see cref="DefaultPath"/>
/// (<c>.params</c> syntax). Every key must be there and no other: the file is the only place these numbers are written.
/// </summary>
public sealed record AssetSpec
{
    /// <summary>The spec of the repository, relative to its root.</summary>
    public const string DefaultPath = "tools/asset-spec.params";

    /// <summary>Lowest and highest texture pixels per meter of a textured surface.</summary>
    public required float TexelMin { get; init; }

    public required float TexelMax { get; init; }

    /// <summary>Longest side of a texture in pixels, and what both sides must be a multiple of.</summary>
    public required int TextureSideMax { get; init; }

    public required int TextureSideMultiple { get; init; }

    /// <summary>Folder names under which a loose <c>.png</c> is a texture (elsewhere it may be a height map or a mask with its own size).</summary>
    public required IReadOnlyList<string> TextureFolders { get; init; }

    /// <summary>Most triangles of a model at its finest level.</summary>
    public required int TrianglesMax { get; init; }

    /// <summary>How many levels of detail (the finest included) a model needs from how many triangles, in rising order.</summary>
    public required IReadOnlyList<(int Triangles, int Levels)> LodLevels { get; init; }

    /// <summary>File names of whole levels in one file: they need no levels of detail, have no triangle limit and keep their material names.</summary>
    public required IReadOnlyList<string> LevelFiles { get; init; }

    /// <summary>How far outside its bounds the origin of a model may lie, in meters.</summary>
    public required float OriginMargin { get; init; }

    public required int AudioSampleRate { get; init; }

    public required int AudioBits { get; init; }

    /// <summary>Channels of a sound that is heard from a place (its <c>.sound</c> attenuates with distance), and of one that is not.</summary>
    public required int AudioChannelsPlaced { get; init; }

    public required int AudioChannelsAmbient { get; init; }

    /// <summary>Shortest length in seconds of a looping sound that is heard from a place, and of one that is not.</summary>
    public required float LoopSecondsPlaced { get; init; }

    public required float LoopSecondsAmbient { get; init; }

    /// <summary>Folder names that are not checked (pictures made from the assets, not assets).</summary>
    public required IReadOnlyList<string> SkipFolders { get; init; }

    private static readonly string[] _keys =
    [
        "texel.min", "texel.max", "texture.side_max", "texture.side_multiple", "texture.folders", "triangles.max", "lod.levels", "level.files",
        "origin.margin", "audio.sample_rate", "audio.bits", "audio.channels_placed", "audio.channels_ambient", "audio.loop_seconds_placed", "audio.loop_seconds_ambient", "skip.folders",
    ];

    /// <summary>Reads a spec file; throws <see cref="FormatException"/> naming the file and the key that is missing, unknown or not a number.</summary>
    public static AssetSpec Load(string path) => Read(ParamFile.Load(path), path);

    /// <summary>Reads spec text; <paramref name="path"/> is only named in errors.</summary>
    public static AssetSpec Parse(string text, string path)
    {
        if (!ParamFile.TryParse(text, out var file, out var error))
            throw new FormatException($"{path}: {error}");
        return Read(file, path);
    }

    private static AssetSpec Read(ParamFile file, string path)
    {
        var unknown = file.Keys.Except(_keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).FirstOrDefault();
        if (unknown != null)
            throw new FormatException($"{path}: line {file.LineOf(unknown)}: unknown key '{unknown}'");
        return new AssetSpec
        {
            TexelMin = Number(file, "texel.min", path),
            TexelMax = Number(file, "texel.max", path),
            TextureSideMax = Whole(file, "texture.side_max", path),
            TextureSideMultiple = Math.Max(1, Whole(file, "texture.side_multiple", path)),
            TextureFolders = Names(file, "texture.folders", path),
            TrianglesMax = Whole(file, "triangles.max", path),
            LodLevels = Levels(file, "lod.levels", path),
            LevelFiles = Names(file, "level.files", path),
            OriginMargin = Number(file, "origin.margin", path),
            AudioSampleRate = Whole(file, "audio.sample_rate", path),
            AudioBits = Whole(file, "audio.bits", path),
            AudioChannelsPlaced = Whole(file, "audio.channels_placed", path),
            AudioChannelsAmbient = Whole(file, "audio.channels_ambient", path),
            LoopSecondsPlaced = Number(file, "audio.loop_seconds_placed", path),
            LoopSecondsAmbient = Number(file, "audio.loop_seconds_ambient", path),
            SkipFolders = Names(file, "skip.folders", path),
        };
    }

    private static string Value(ParamFile file, string key, string path)
    {
        if (!file.TryGetString(key, out var value))
            throw new FormatException($"{path}: missing key '{key}'");
        return value;
    }

    private static float Number(ParamFile file, string key, string path)
    {
        if (!float.TryParse(Value(file, key, path), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            throw new FormatException($"{path}: line {file.LineOf(key)}: '{key}' is not a number");
        return number;
    }

    private static int Whole(ParamFile file, string key, string path)
    {
        if (!int.TryParse(Value(file, key, path), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            throw new FormatException($"{path}: line {file.LineOf(key)}: '{key}' is not a whole number");
        return number;
    }

    /// <summary>Pairs written <c>triangles:levels</c>, as in <c>300:2 2000:3</c>.</summary>
    private static (int Triangles, int Levels)[] Levels(ParamFile file, string key, string path)
    {
        var result = new List<(int Triangles, int Levels)>();
        foreach (var pair in Names(file, key, path))
        {
            var parts = pair.Split(':');
            if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var triangles) || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var levels))
                throw new FormatException($"{path}: line {file.LineOf(key)}: '{key}' is not a list of triangles:levels");
            result.Add((triangles, levels));
        }
        return [.. result.OrderBy(pair => pair.Triangles)];
    }

    private static string[] Names(ParamFile file, string key, string path) => Value(file, key, path).Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
