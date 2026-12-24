using System.Globalization;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Runtime;

/// <summary>Exit codes of every program on the runtime: 0 success, 1 runtime error (including wgpu error callbacks), 2 bad arguments.</summary>
public static class ExitCodes
{
    public const int Success = 0;
    public const int RuntimeError = 1;
    public const int ArgumentError = 2;
}

/// <summary>
/// What a run is started with: the scene, where its output goes, the window, and the limits of a hidden run. A game's
/// exe reads them from its command line (<see cref="Usage"/>, <see cref="TryParse"/>); a shell with more options derives
/// from this class and adds its own (<see cref="TrySwitch"/>, <see cref="TakesValue"/>, <see cref="TryApply"/>).
/// </summary>
public class RunOptions
{
    public const string Usage = """
        [--scene <name of a scene of the game|path.scene/.world>] [--params <file>] [--out <dir>] [--size 1280x720] [--seed N] [--no-audio]
        [--cam px,py,pz,yawDeg,pitchDeg] [--camera <index|name>] [--cam-to px,py,pz,yawDeg,pitchDeg] [--frames N] [--bake-dir <dir>]
        [--settings <file>] [--content <dir>] [--load-slowdown N]
        [--start-minimized] [--exit-after <seconds>]   (shown window only)
        [--hidden|--show] [--max-fps 265] [--max-seconds 120]   (tests: no window)
        """;

    public string Scene { get; set; } = "triangle";

    public string? Out { get; set; }

    public int Width { get; set; } = 1280;

    public int Height { get; set; } = 720;

    public CameraPose? Camera { get; set; }

    /// <summary>--cam-to: with --cam and --frames, the camera moves linearly from --cam to this pose over the frames.</summary>
    public CameraPose? CameraTo { get; set; }

    /// <summary>--camera: index or name of a camera in the scene file (--cam wins when both are given).</summary>
    public string? CameraName { get; set; }

    public string? Params { get; set; }

    /// <summary>0 = not given (a window runs until closed).</summary>
    public int Frames { get; set; }

    /// <summary>--bake-dir: probe bake cache folder (default out/bake under the content root, else %TEMP%/zengine-bake).</summary>
    public string? BakeDir { get; set; }

    /// <summary>The simulation runs in the window (a game's exe always plays; the development shell's <c>--play</c>).</summary>
    public bool Play { get; set; }

    /// <summary>--no-audio: the window run stays silent and opens no playback device.</summary>
    public bool NoAudio { get; set; }

    /// <summary>--load-slowdown: a streamed world loads this many times slower, to see what late cells do (1 = off).</summary>
    public int LoadSlowdown { get; set; } = 1;

    /// <summary>--start-minimized: window mode opens minimized (idle CPU measurement).</summary>
    public bool StartMinimized { get; set; }

    /// <summary>--exit-after: window mode closes after this many seconds of loop time (0 = off).</summary>
    public double ExitAfterSeconds { get; set; }

    /// <summary>--seed: world seed of the play session.</summary>
    public ulong Seed { get; set; } = 1;

    /// <summary>--settings: the player's settings file, in place of the one in the user's application data.</summary>
    public string? Settings { get; set; }

    /// <summary>--hidden: a window run without a visible window (<see cref="RunWindow"/>).</summary>
    public bool Hidden { get; set; }

    /// <summary>--show: the window is visible although something else would hide it (a UI script).</summary>
    public bool Show { get; set; }

    /// <summary>--max-fps: most frames per second of a hidden run.</summary>
    public int MaxFps { get; set; } = 265;

    /// <summary>--max-seconds: a hidden run that takes longer, loading included, fails.</summary>
    public int MaxSeconds { get; set; } = 120;

    /// <summary>--content: the menus come from its <c>ui/</c> folder; the editor also puts new scenes and prefabs there, in place of the game's own folder.</summary>
    public string? Content { get; set; }

    /// <summary>Reads a game's command line into <paramref name="options"/>, which holds the game's defaults.</summary>
    public static bool TryParse(string[] args, RunOptions options, out string error) => options.Parse(args, out error) && options.Check(out error);

    /// <summary>Applies every argument; <paramref name="error"/> names the first one that is unknown or malformed.</summary>
    protected bool Parse(string[] args, out string error)
    {
        error = "";
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TrySwitch(arg))
                continue;
            if (!TakesValue(arg))
            {
                error = $"unknown argument '{arg}'";
                return false;
            }
            if (i + 1 >= args.Length)
            {
                error = $"{arg} needs a value";
                return false;
            }
            var value = args[++i];
            if (!TryApply(arg, value, out error))
                return false;
        }
        return true;
    }

    /// <summary>Sets the option without a value called <paramref name="name"/>; false when there is none.</summary>
    protected virtual bool TrySwitch(string name)
    {
        switch (name)
        {
            case "--no-audio":
                NoAudio = true;
                return true;
            case "--hidden":
                Hidden = true;
                return true;
            case "--show":
                Show = true;
                return true;
            case "--start-minimized":
                StartMinimized = true;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Whether <paramref name="name"/> is an option with a value.</summary>
    protected virtual bool TakesValue(string name) => name is "--scene" or "--out" or "--size" or "--cam" or "--camera" or "--params" or "--frames" or "--bake-dir" or "--cam-to" or "--load-slowdown" or "--seed" or "--settings" or "--content" or "--max-fps" or "--max-seconds" or "--exit-after";

    /// <summary>What the options exclude among themselves.</summary>
    protected virtual bool Check(out string error)
    {
        error = "";
        if (Hidden && Show)
            error = "--hidden and --show exclude each other";
        else if (CameraTo != null && Camera == null)
            error = "--cam-to needs --cam (the start pose)";
        else if ((StartMinimized || ExitAfterSeconds > 0) && Hidden)
            error = "--start-minimized and --exit-after need a shown window";
        return error.Length == 0;
    }

    /// <summary>Sets the option <paramref name="name"/> to <paramref name="value"/>.</summary>
    protected virtual bool TryApply(string name, string value, out string error)
    {
        error = "";
        switch (name)
        {
            case "--scene":
                Scene = value;
                return true;
            case "--out":
                Out = value;
                return true;
            case "--params":
                Params = value;
                return true;
            case "--camera":
                CameraName = value;
                return true;
            case "--bake-dir":
                BakeDir = value;
                return true;
            case "--settings":
                Settings = value;
                return true;
            case "--content":
                Content = value;
                return true;
            case "--seed":
                if (ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seed))
                {
                    Seed = seed;
                    return true;
                }
                error = $"--seed expects an unsigned decimal integer, got '{value}'";
                return false;
            case "--frames":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var frames) && frames > 0)
                {
                    Frames = frames;
                    return true;
                }
                error = $"--frames expects a positive integer, got '{value}'";
                return false;
            case "--max-fps":
            case "--max-seconds":
                if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit is > 0 and <= 10000)
                {
                    if (name == "--max-fps")
                        MaxFps = limit;
                    else
                        MaxSeconds = limit;
                    return true;
                }
                error = $"{name} expects 1..10000, got '{value}'";
                return false;
            case "--load-slowdown":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var slowdown) && slowdown is > 0 and <= 1000)
                {
                    LoadSlowdown = slowdown;
                    return true;
                }
                error = $"--load-slowdown expects 1..1000, got '{value}'";
                return false;
            case "--exit-after":
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
                {
                    ExitAfterSeconds = seconds;
                    return true;
                }
                error = $"--exit-after expects a positive number of seconds, got '{value}'";
                return false;
            case "--size":
                return TryParseSize(value, out error);
            case "--cam-to":
                if (!TryParsePose(name, value, out var to, out error))
                    return false;
                CameraTo = to;
                return true;
            default:
                if (!TryParsePose(name, value, out var pose, out error))
                    return false;
                Camera = pose;
                return true;
        }
    }

    private bool TryParseSize(string value, out string error)
    {
        error = $"--size expects WIDTHxHEIGHT, got '{value}'";
        var parts = value.Split('x', 'X');
        if (parts.Length != 2)
            return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width) || width <= 0)
            return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var height) || height <= 0)
            return false;
        Width = width;
        Height = height;
        error = "";
        return true;
    }

    private static bool TryParsePose(string name, string value, out CameraPose pose, out string error)
    {
        pose = default;
        error = $"{name} expects px,py,pz,yawDeg,pitchDeg, got '{value}'";
        var parts = value.Split(',');
        if (parts.Length != 5)
            return false;
        var numbers = new float[5];
        for (var i = 0; i < 5; i++)
        {
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]))
                return false;
        }
        pose = new CameraPose(new Vector3(numbers[0], numbers[1], numbers[2]), numbers[3] * MathUtil.DegToRad, numbers[4] * MathUtil.DegToRad);
        error = "";
        return true;
    }
}
