using ZEngine.Core;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>
/// Where a run finds its files. The content root is the folder every path in scenes, replays and <see cref="IGame"/> is
/// relative to: the repository while developing, the folder of the exe in a published game (its asset folder is copied
/// there under the same relative path). A game's own content is in <see cref="IGame.AssetRoot"/> below it.
/// </summary>
public static class ContentPaths
{
    public const string Marker = "ZEngine.slnx";

    /// <summary>The engine's default of the global weather time constants (docs/雨淋潮湿.md 第 3 节), relative to the repository; also compiled in.</summary>
    public const string WeatherDefaults = "src/ZEngine.Runtime/Defaults/weather.params";

    private const string WeatherFile = "weather.params";

    /// <summary>Walks up from the executable (then the working directory) to the folder containing ZEngine.slnx.</summary>
    public static string? FindRoot()
    {
        return FindUp(AppContext.BaseDirectory, File.Exists, Marker) ?? FindUp(Environment.CurrentDirectory, File.Exists, Marker);
    }

    /// <summary>
    /// The same for a game's exe: the folder of the executable when the game's asset folder is in it (a published game),
    /// else the repository, else a folder above the executable that holds the asset folder.
    /// </summary>
    public static string? FindRoot(IGame game)
    {
        var beside = AppContext.BaseDirectory;
        if (Directory.Exists(Path.Combine(beside, game.AssetRoot)))
            return Path.GetFullPath(beside);
        return FindRoot() ?? FindUp(beside, Directory.Exists, game.AssetRoot);
    }

    private static string? FindUp(string start, Func<string, bool> exists, string name)
    {
        for (var directory = new DirectoryInfo(start); directory != null; directory = directory.Parent)
        {
            if (exists(Path.Combine(directory.FullName, name)))
                return directory.FullName;
        }
        return null;
    }

    /// <summary>Gives a world that starts from a seed its weather and day constants.</summary>
    public static void LoadRates(World world, string? root, IGame game)
    {
        if (world.Get<WeatherField>() is { } weather)
            weather.Rates = LoadWeatherRates(root, game);
        if (world.Get<DayField>() is { } day)
            day.Rates = LoadDayRates(root, game);
    }

    /// <summary>The length of the day, dawn and dusk a play session or a seed replay starts with, from the same file as <see cref="LoadWeatherRates"/>.</summary>
    public static DayRates LoadDayRates(string? root, IGame game) => DayRates.Read(LoadWeather(root, game));

    /// <summary>
    /// The weather time constants a play session or a seed replay of <paramref name="game"/> starts with: the game's own
    /// <c>weather.params</c> in its asset folder, else the engine's (<see cref="WeatherDefaults"/> in the repository, the
    /// compiled-in copy elsewhere).
    /// </summary>
    public static WeatherRates LoadWeatherRates(string? root, IGame game) => WeatherRates.Read(LoadWeather(root, game));

    private static ParamFile LoadWeather(string? root, IGame game)
    {
        foreach (var path in (ReadOnlySpan<string>)[root == null ? "" : Path.Combine(root, game.AssetRoot, WeatherFile), root == null ? "" : Path.Combine(root, WeatherDefaults)])
        {
            if (File.Exists(path))
                return ParamFile.Load(path);
        }
        const string resource = "ZEngine.Runtime.Defaults." + WeatherFile;
        using var stream = typeof(ContentPaths).Assembly.GetManifestResourceStream(resource) ?? throw new FileNotFoundException($"embedded file '{resource}' not found");
        using var reader = new StreamReader(stream);
        if (!ParamFile.TryParse(reader.ReadToEnd(), out var file, out var error))
            throw new FormatException($"{resource}: {error}");
        return file;
    }

    /// <summary>Folder of the generated particle WGSL (derived data): out/particles under the content root, else the temp folder.</summary>
    public static string ParticleDirectory(string? root)
    {
        if (root != null)
            return Path.Combine(root, "out", "particles");
        return Path.Combine(Path.GetTempPath(), "zengine-particles");
    }

    /// <summary>Probe bake cache folder: --bake-dir, else out/bake under the content root, else %TEMP%/zengine-bake.</summary>
    public static string BakeDirectory(string? requested, string? root)
    {
        if (requested != null)
            return Path.GetFullPath(requested);
        if (root != null)
            return Path.Combine(root, "out", "bake");
        return Path.Combine(Path.GetTempPath(), "zengine-bake");
    }

    /// <summary>Folder of the cells derived from streamed worlds: .cache/stream under the content root, else the temp folder.</summary>
    public static string StreamCacheDirectory(string? root) => Path.Combine(root ?? Path.Combine(Path.GetTempPath(), "zengine"), ".cache", "stream");

    /// <summary>How text files name a file: relative to the content root when it is under it, else the full path; with '/'.</summary>
    public static string Reference(string path, string? root)
    {
        var fullPath = Path.GetFullPath(path);
        if (root == null)
            return fullPath.Replace('\\', '/');
        var relative = Path.GetRelativePath(root, fullPath);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return fullPath.Replace('\\', '/');
        return relative.Replace('\\', '/');
    }

    /// <summary>Resolves a user path against the working directory first, then the content root.</summary>
    public static string? Resolve(string path, string? root)
    {
        if (File.Exists(path))
            return Path.GetFullPath(path);
        if (root == null || Path.IsPathRooted(path))
            return null;
        var candidate = Path.Combine(root, path);
        if (File.Exists(candidate))
            return Path.GetFullPath(candidate);
        return null;
    }
}
