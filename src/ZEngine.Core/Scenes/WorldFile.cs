using System.Numerics;

namespace ZEngine.Core.Scenes;

/// <summary>An opening between two regions: where one can go, see or hear from one into the other.</summary>
/// <param name="From">Entity id of one region.</param>
/// <param name="To">Entity id of the other; passages work both ways.</param>
/// <param name="Position">Middle of the opening.</param>
/// <param name="Size">Edge lengths of the box around the opening.</param>
public readonly record struct WorldPassage(string Name, string From, string To, Vector3 Position, Vector3 Size);

/// <summary>
/// The text of a <c>.world</c> file (docs/场景格式.md 第 9 节): which region files make up a world, the passages between the
/// regions and the streaming numbers. Read strictly; the editor changes it line by line with <see cref="ParamDocument"/>.
/// </summary>
public sealed class WorldFile
{
    public const string Extension = ".world";

    private WorldFile(string path, WorldStreamSettings stream, IReadOnlyList<string> regionFiles, IReadOnlyList<WorldPassage> passages)
    {
        Path = path;
        Stream = stream;
        RegionFiles = regionFiles;
        Passages = passages;
    }

    public string Path { get; }

    public WorldStreamSettings Stream { get; }

    /// <summary>Region files in the order of their names in the world file, as paths beside <see cref="Path"/>.</summary>
    public IReadOnlyList<string> RegionFiles { get; }

    /// <summary>In ordinal name order.</summary>
    public IReadOnlyList<WorldPassage> Passages { get; }

    /// <summary>
    /// The only region is not written anywhere: it was put around everything the scene draws, far backdrops included, so its
    /// box says nothing about where light matters. A region somebody wrote does: its box is where the probes go.
    /// </summary>
    public bool IsRegionImplied { get; private init; }

    public static bool IsWorld(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The world that one scene file is when it is opened alone (docs/场景与世界合一.md 2.2): that file as its only region, no
    /// passages, every cell kept (<see cref="WorldStreamSettings.Resident"/>). It exists in memory only and its
    /// <see cref="Path"/> is the scene file.
    /// </summary>
    /// <param name="isRegionImplied">The file has no region of its own.</param>
    public static WorldFile Single(string scenePath, bool isRegionImplied = false) => new(scenePath, WorldStreamSettings.Resident(), [scenePath], []) { IsRegionImplied = isRegionImplied };

    public static WorldFile Load(string path) => Parse(File.ReadAllText(path), path);

    /// <summary>Parses world text; throws <see cref="FormatException"/> naming the file and the key.</summary>
    public static WorldFile Parse(string text, string path)
    {
        if (!ParamFile.TryParse(text, out var file, out var error))
            throw new FormatException($"{path}: {error}");
        try
        {
            return Read(new ParamReader(file), path);
        }
        catch (FormatException e)
        {
            throw new FormatException($"{path}: {e.Message}", e);
        }
    }

    private static WorldFile Read(ParamReader reader, string path)
    {
        var stream = new WorldStreamSettings(reader.GetFloat("stream.cell"), reader.GetFloat("stream.active_radius"), reader.GetFloat("stream.focus_speed"), reader.GetFloat("stream.keep_margin"), reader.GetInt32("stream.activation_ticks"));
        if (stream.Problem() is { } problem)
            throw new FormatException(problem);
        var directory = System.IO.Path.GetDirectoryName(path) ?? "";
        var regions = new List<string>();
        foreach (var name in Names(reader, "region"))
        {
            var file = reader.GetString($"region.{name}.file");
            if (!file.EndsWith(SceneFile.SceneExtension, StringComparison.OrdinalIgnoreCase))
                throw new FormatException($"region.{name}.file must be a {SceneFile.SceneExtension} file");
            var regionPath = System.IO.Path.Combine(directory, file);
            if (regions.Contains(regionPath, StringComparer.OrdinalIgnoreCase))
                throw new FormatException($"region.{name}.file: {file} is listed twice");
            regions.Add(regionPath);
        }
        if (regions.Count == 0)
            throw new FormatException("a world needs at least one region.<name>.file");
        var passages = Names(reader, "passage").Select(name => ReadPassage(reader, name)).ToArray();
        reader.EnsureAllRead();
        return new WorldFile(path, stream, regions, passages);
    }

    private static WorldPassage ReadPassage(ParamReader reader, string name)
    {
        var prefix = $"passage.{name}.";
        var passage = new WorldPassage(name, reader.GetString(prefix + "from"), reader.GetString(prefix + "to"), ReadVector(reader, prefix + "position"), ReadVector(reader, prefix + "size"));
        if (!SceneNames.IsFileEntityId(passage.From) || !SceneNames.IsFileEntityId(passage.To) || passage.From == passage.To)
            throw new FormatException($"{prefix}from and .to must be the entity ids of two regions");
        if (!(passage.Size.X >= 0f && passage.Size.Y >= 0f && passage.Size.Z >= 0f))
            throw new FormatException($"{prefix}size must not be negative");
        return passage;
    }

    private static string[] Names(ParamReader reader, string kind)
    {
        var names = reader.Keys.Where(key => key.StartsWith(kind + ".", StringComparison.Ordinal)).Select(key => key.Split('.')[1]).Distinct(StringComparer.Ordinal).ToArray();
        if (names.FirstOrDefault(name => !SceneNames.IsSegment(name)) is { } wrong)
            throw new FormatException($"'{kind}.{wrong}': a name is [a-z][a-z0-9_]*");
        return names;
    }

    private static Vector3 ReadVector(ParamReader reader, string key)
    {
        var text = reader.GetString(key);
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Span<float> values = stackalloc float[3];
        for (var i = 0; i < 3; i++)
        {
            if (parts.Length != 3 || !float.TryParse(parts[i], System.Globalization.CultureInfo.InvariantCulture, out values[i]) || !float.IsFinite(values[i]))
                throw new FormatException($"key '{key}' must be three numbers 'x y z', got '{text}'");
        }
        return new Vector3(values);
    }
}
