using System.Globalization;
using ZEngine.Core;

namespace ZCompare;

/// <summary>
/// Picture tolerance. A pixel differs when any channel is off by more than <see cref="Channel"/> (0..255); a scene
/// passes while the differing share of its pixels is at most <see cref="Pixels"/> (0..1).
/// </summary>
internal readonly record struct Tolerance(int Channel, double Pixels)
{
    /// <summary>Component-wise minimum: a raised tolerance does not take effect before it is on the trunk.</summary>
    public static Tolerance Stricter(Tolerance a, Tolerance b) => new(Math.Min(a.Channel, b.Channel), Math.Min(a.Pixels, b.Pixels));
}

/// <summary>One test scene of the manifest. <see cref="Fields"/> keeps the raw text of every field for diffing.</summary>
internal sealed class SceneSpec
{
    /// <summary>Fields that define what is rendered (the per-scene tolerance override is not one of them).</summary>
    public static readonly string[] DefinitionFields = ["scene", "params", "camera", "size", "frames", "seed", "content"];

    public required string Name { get; init; }

    public required IReadOnlyDictionary<string, string> Fields { get; init; }

    /// <summary>Built-in scene name or repository-relative scene file.</summary>
    public string Scene => Fields["scene"];

    public string Params => Fields["params"];

    /// <summary>"default", an index or name of a camera in the scene file, or px,py,pz,yawDeg,pitchDeg.</summary>
    public string Camera => Fields["camera"];

    public int Width { get; init; }

    public int Height { get; init; }

    public int Frames { get; init; }

    public ulong Seed { get; init; }

    /// <summary>Extra repository-relative files or folders the picture depends on (besides scene and params).</summary>
    public IReadOnlyList<string> Content { get; init; } = [];

    public int? ChannelOverride { get; init; }

    public double? PixelsOverride { get; init; }

    /// <summary>Paths whose change counts as a change of this scene's content.</summary>
    public IEnumerable<string> ContentPaths => Content.Prepend(Params).Prepend(Scene);

    /// <summary>ZTestbed command line that renders this scene's frame.png into <paramref name="outDirectory"/>.</summary>
    public List<string> TestbedArguments(string outDirectory)
    {
        var arguments = new List<string> { "--headless", "--out", outDirectory, "--scene", Scene, "--params", Params, "--size", $"{Width}x{Height}", "--frames", Frames.ToString(CultureInfo.InvariantCulture), "--seed", Seed.ToString(CultureInfo.InvariantCulture) };
        if (Camera == SceneManifest.DefaultCamera)
            return arguments;
        arguments.Add(Camera.Contains(',') ? "--cam" : "--camera");
        arguments.Add(Camera);
        return arguments;
    }
}

/// <summary>
/// The committed list of picture-comparison scenes (testbed/visual-tests.params, <see cref="ParamFile"/> syntax):
/// <c>tolerance.channel</c>, <c>tolerance.pixels</c> and for every scene <c>scene.&lt;name&gt;.scene|params|camera|size|
/// frames|seed|content</c>, optionally <c>scene.&lt;name&gt;.tolerance.channel|pixels</c>. Every field is written out;
/// unknown keys are errors.
/// </summary>
internal sealed class SceneManifest
{
    public const string RelativePath = "testbed/visual-tests.params";
    public const string DefaultCamera = "default";
    public const string NoContent = "none";

    private const string ScenePrefix = "scene.";
    private const string ChannelKey = "tolerance.channel";
    private const string PixelsKey = "tolerance.pixels";

    public required Tolerance Default { get; init; }

    /// <summary>Sorted by name.</summary>
    public required IReadOnlyList<SceneSpec> Scenes { get; init; }

    public SceneSpec? Find(string name) => Scenes.FirstOrDefault(scene => scene.Name == name);

    public Tolerance ToleranceFor(SceneSpec scene) => new(scene.ChannelOverride ?? Default.Channel, scene.PixelsOverride ?? Default.Pixels);

    public static bool TryParse(string text, out SceneManifest manifest, out string error)
    {
        manifest = new SceneManifest { Default = default, Scenes = [] };
        if (!ParamFile.TryParse(text, out var file, out error))
            return false;
        var scenes = new SortedDictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var key in file.Keys)
        {
            file.TryGetString(key, out var value);
            if (key is ChannelKey or PixelsKey)
                continue;
            var dot = key.IndexOf('.', ScenePrefix.Length);
            if (!key.StartsWith(ScenePrefix, StringComparison.Ordinal) || dot < 0)
            {
                error = $"unknown key '{key}'";
                return false;
            }
            var name = key[ScenePrefix.Length..dot];
            var field = key[(dot + 1)..];
            if (!IsSceneName(name))
            {
                error = $"scene name '{name}' must be lower-case letters, digits and '_'";
                return false;
            }
            if (!SceneSpec.DefinitionFields.Contains(field) && field is not (ChannelKey or PixelsKey))
            {
                error = $"unknown key '{key}'";
                return false;
            }
            if (!scenes.TryGetValue(name, out var fields))
                scenes[name] = fields = new Dictionary<string, string>(StringComparer.Ordinal);
            fields[field] = value;
        }
        if (!TryGetTolerance(file, ChannelKey, PixelsKey, out var channel, out var pixels, out error))
            return false;
        if (channel == null || pixels == null)
        {
            error = $"{ChannelKey} and {PixelsKey} are required";
            return false;
        }
        var specs = new List<SceneSpec>();
        foreach (var (name, fields) in scenes)
        {
            if (!TryBuild(file, name, fields, out var spec, out error))
                return false;
            specs.Add(spec!);
        }
        manifest = new SceneManifest { Default = new Tolerance(channel.Value, pixels.Value), Scenes = specs };
        return true;
    }

    private static bool TryBuild(ParamFile file, string name, Dictionary<string, string> fields, out SceneSpec? spec, out string error)
    {
        spec = null;
        var prefix = $"{ScenePrefix}{name}.";
        foreach (var field in SceneSpec.DefinitionFields)
        {
            if (fields.ContainsKey(field))
                continue;
            error = $"{prefix}{field} is missing (every field is written out)";
            return false;
        }
        var size = fields["size"].Split('x');
        if (size.Length != 2 || !TryPositive(size[0], out var width) || !TryPositive(size[1], out var height))
        {
            error = $"{prefix}size expects WIDTHxHEIGHT, got '{fields["size"]}'";
            return false;
        }
        if (!TryPositive(fields["frames"], out var frames))
        {
            error = $"{prefix}frames expects a positive integer, got '{fields["frames"]}'";
            return false;
        }
        if (!ulong.TryParse(fields["seed"], NumberStyles.None, CultureInfo.InvariantCulture, out var seed))
        {
            error = $"{prefix}seed expects an unsigned integer, got '{fields["seed"]}'";
            return false;
        }
        var camera = fields["camera"];
        if (camera.Contains(',') && (camera.Split(',').Length != 5 || camera.Split(',').Any(part => !float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out _))))
        {
            error = $"{prefix}camera expects 'default', a camera index or name, or px,py,pz,yawDeg,pitchDeg, got '{camera}'";
            return false;
        }
        if (!TryGetTolerance(file, prefix + ChannelKey, prefix + PixelsKey, out var channel, out var pixels, out error))
            return false;
        var content = fields["content"] == NoContent ? [] : fields["content"].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        spec = new SceneSpec { Name = name, Fields = fields, Width = width, Height = height, Frames = frames, Seed = seed, Content = content, ChannelOverride = channel, PixelsOverride = pixels };
        return true;
    }

    private static bool TryGetTolerance(ParamFile file, string channelKey, string pixelsKey, out int? channel, out double? pixels, out string error)
    {
        channel = null;
        pixels = null;
        error = "";
        if (file.TryGetString(channelKey, out var channelText))
        {
            if (!int.TryParse(channelText, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value > 255)
            {
                error = $"{channelKey} expects an integer 0..255, got '{channelText}'";
                return false;
            }
            channel = value;
        }
        if (file.TryGetString(pixelsKey, out var pixelsText))
        {
            if (!double.TryParse(pixelsText, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !(value >= 0 && value <= 1))
            {
                error = $"{pixelsKey} expects a share of pixels 0..1, got '{pixelsText}'";
                return false;
            }
            pixels = value;
        }
        return true;
    }

    private static bool TryPositive(string text, out int value) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;

    private static bool IsSceneName(string name) => name.Length > 0 && name.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');
}
