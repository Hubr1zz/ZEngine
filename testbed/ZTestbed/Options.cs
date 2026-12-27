using System.Globalization;
using ZEngine.Runtime;

namespace ZTestbed;

/// <summary>Command line: see <see cref="Usage"/>. What every run on the runtime has is in <see cref="RunOptions"/>; here is what only the testbed has.</summary>
public sealed class Options : RunOptions
{
    public new const string Usage = """
        ZTestbed [--scene triangle|shadowbox|paletteplane|fogplane|lizard|creatures|<path.scene/.world/.glb/.gltf>] [--headless] [--out <dir>] [--size 1280x720] [--play] [--seed N] [--no-audio]
                 [--game proto|empty]
                 [--cam px,py,pz,yawDeg,pitchDeg] [--camera <index|name>] [--params <file>] [--frames N] [--bench]
                 [--bake-dir <dir>] [--cam-to px,py,pz,yawDeg,pitchDeg] [--save-every N] [--load-slowdown N]
                 [--settings <file>] [--content <dir>] [--ui <screen|file.ui>] [--ui-scale 1.5]
                 [--start-minimized] [--exit-after <seconds>]   (window mode only)
                 [--hidden|--show] [--max-fps 265] [--max-seconds 120]   (tests: no window, the default with a UI script)
        ZTestbed --replay <file.replay> [--game proto|empty] [--out <dir>] [--trace <key prefixes, comma separated>] [--load-slowdown N]
        ZTestbed --edit [--scene <path.scene>] [--game proto|empty] [--size 1600x900]   (level editor, development builds; tools/editor.ps1)
        ZTestbed --import-materials <path.glb/.gltf> --out-file <file.materials> [--params <file>]
        ZTestbed --derive-closed-palette <open.palette> --out-file <closed.palette>
        ZTestbed scenes check|format|import ...   (scene text tools; 'ZTestbed scenes' prints their usage)
        ZTestbed ids list|refs|rename|delete|check ...   (D17 id tools; 'ZTestbed ids' prints their usage)
        ZTestbed assets check ...   (models, textures and sounds against the asset spec; 'ZTestbed assets' prints its usage)
        ZTestbed audio-demo [--wav <file.wav>]   (listening tour; tools/listen-audio.ps1)
        """;

    /// <summary>--game: which game (<see cref="GameCatalog"/>) runs --play, --replay and the game's scenes (lizard, creatures).</summary>
    public string Game { get; private set; } = GameCatalog.Default;

    public bool Headless { get; private set; }

    /// <summary>--save-every N: headless runs also write frame_####.png every N frames (0 = off).</summary>
    public int SaveEvery { get; private set; }

    public bool Bench { get; private set; }

    /// <summary>--import-materials: scene file whose .materials mapping is written to <see cref="OutFile"/>.</summary>
    public string? ImportMaterials { get; private set; }

    /// <summary>--derive-closed-palette: open palette from which the louver-closed palette is written to <see cref="OutFile"/>.</summary>
    public string? DeriveClosedPalette { get; private set; }

    public string? OutFile { get; private set; }

    /// <summary>--replay: replay file to re-run headless and check against its end hash.</summary>
    public string? Replay { get; private set; }

    /// <summary>--trace: with --replay, per tick the state hash and the state keys starting with one of these prefixes (to out/trace.txt with --out, else stdout).</summary>
    public string[]? Trace { get; private set; }

    /// <summary>--ui: with --headless, a screen (its name, or a .ui file) drawn over the frame; its rectangles go to <c>ui_rects.txt</c>.</summary>
    public string? Ui { get; private set; }

    /// <summary>--ui-scale: pixels per point for <see cref="Ui"/>.</summary>
    public float UiScale { get; private set; } = 1f;

#if DEBUG
    /// <summary>--resume (development builds, written by 重启并回放): replay from the seed to fast-forward --play to the restart moment.</summary>
    public string? Resume { get; private set; }

    /// <summary>--edit (development builds): the level editor (<c>tools/editor.ps1</c>); <see cref="RunOptions.Scene"/> is the scene to open when <see cref="SceneGiven"/>.</summary>
    public bool Edit { get; private set; }

    public bool SceneGiven { get; private set; }

    /// <summary>The same options for playing another scene file.</summary>
    public Options ForScene(string path)
    {
        var copy = (Options)MemberwiseClone();
        copy.Scene = path;
        return copy;
    }

    /// <summary>--ui-gallery (development builds): opens 帮助 &gt; 组件样张 at start (<c>tools/ui-gallery.ps1</c>).</summary>
    public bool UiGallery { get; private set; }
#endif

    public static bool TryParse(string[] args, out Options options, out string error)
    {
        options = new Options();
        return options.Parse(args, out error) && options.Check(out error);
    }

    protected override bool TrySwitch(string name)
    {
        switch (name)
        {
            case "--headless":
                Headless = true;
                return true;
            case "--bench":
                Bench = true;
                return true;
            case "--play":
                Play = true;
                return true;
#if DEBUG
            case "--edit":
                Edit = true;
                return true;
            case "--ui-gallery":
                UiGallery = true;
                return true;
#endif
            default:
                return base.TrySwitch(name);
        }
    }

    protected override bool TakesValue(string name)
    {
#if DEBUG
        if (name == "--resume")
            return true;
#endif
        return name is "--game" or "--import-materials" or "--derive-closed-palette" or "--out-file" or "--save-every" or "--replay" or "--trace" or "--ui" or "--ui-scale" || base.TakesValue(name);
    }

    protected override bool Check(out string error)
    {
        error = "";
        if ((ImportMaterials != null || DeriveClosedPalette != null) && OutFile == null)
        {
            error = "--out-file is required with --import-materials and --derive-closed-palette";
            return false;
        }
        if (Hidden && Show)
        {
            error = "--hidden and --show exclude each other";
            return false;
        }
        if (Trace != null && Replay == null)
        {
            error = "--trace needs --replay";
            return false;
        }
        if (CameraTo != null && Camera == null)
        {
            error = "--cam-to needs --cam (the start pose)";
            return false;
        }
        if (Play && (Headless || Bench))
        {
            error = "--play needs window mode";
            return false;
        }
        if ((StartMinimized || ExitAfterSeconds > 0) && (Headless || Bench || Replay != null || Hidden))
        {
            error = "--start-minimized and --exit-after need window mode with a shown window";
            return false;
        }
        if (Bench)
            Headless = true;
        if (Ui != null && !Headless)
        {
            error = "--ui needs --headless";
            return false;
        }
        if (Headless && string.IsNullOrEmpty(Out))
        {
            error = "--out is required with --headless";
            return false;
        }
        return true;
    }

    protected override bool TryApply(string name, string value, out string error)
    {
        error = "";
        switch (name)
        {
#if DEBUG
            case "--scene":
                SceneGiven = true;
                return base.TryApply(name, value, out error);
            case "--resume":
                Resume = value;
                return true;
#endif
            case "--game":
                Game = value;
                return true;
            case "--import-materials":
                ImportMaterials = value;
                return true;
            case "--derive-closed-palette":
                DeriveClosedPalette = value;
                return true;
            case "--out-file":
                OutFile = value;
                return true;
            case "--replay":
                Replay = value;
                return true;
            case "--ui":
                Ui = value;
                return true;
            case "--ui-scale":
                if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale) && scale is >= 0.5f and <= 4f)
                {
                    UiScale = scale;
                    return true;
                }
                error = $"--ui-scale expects 0.5..4, got '{value}'";
                return false;
            case "--trace":
                Trace = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                return true;
            case "--save-every":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var every) && every > 0)
                {
                    SaveEvery = every;
                    return true;
                }
                error = $"--save-every expects a positive integer, got '{value}'";
                return false;
            default:
                return base.TryApply(name, value, out error);
        }
    }
}
