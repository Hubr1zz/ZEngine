using System.Numerics;
using System.Text;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Tools;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>The palettes of one region as the panels show them.</summary>
/// <param name="Strip">Of the palette the picture shows, which is the world's while its own cannot be used.</param>
/// <param name="IsDefault">It has none of its own and shows the world's.</param>
/// <param name="OpenProblem">Why the palette for open louvers is not shown, or null.</param>
/// <param name="ProblemFile">The palette file to repair, from the asset root; null when the text of the scene is wrong.</param>
internal sealed record RegionPaletteLook(Vector4[] Strip, Vector4 Main, bool IsDefault, string? OpenProblem, string? ClosedProblem, string? ProblemFile)
{
    /// <summary>For the red dot of the region list.</summary>
    public string? Problem { get; } = ProblemFile == null ? OpenProblem ?? ClosedProblem : $"{OpenProblem ?? ClosedProblem}\n点击打开 {Path.GetFileName(ProblemFile)}";
}

/// <summary>
/// What the panels show of the palettes of regions (docs/引擎内表现设计.md 39): colors and problems of each region, and the
/// picture with a palette the person only points at.
/// </summary>
internal sealed class RegionPaletteView(EditorContext editor, SceneView view)
{
    /// <summary>More rows would not fit a tooltip.</summary>
    private const int MostRows = 8;

    private readonly Dictionary<string, RegionPaletteLook> _looks = new(StringComparer.Ordinal);
    private (int Document, int Files, RegionPalettes Palettes) _cached = (-1, -1, RegionPalettes.None);
    private string _said = "";
    private (string Field, string Reference, int Document) _pointed = ("", "", -1);
    private bool _isPointing;

    /// <summary>Changes with what <see cref="Of"/> says.</summary>
    public int Version { get; private set; }

    /// <param name="region">Id of the region's entity.</param>
    public RegionPaletteLook Of(string region)
    {
        if (_looks.TryGetValue(region, out var known))
            return known;
        var look = Make(region);
        _looks.Add(region, look);
        return look;
    }

    /// <summary>Shows the selected regions with another palette in <paramref name="field"/> of their component for as long as it is called every frame.</summary>
    public void Point(string field, string reference)
    {
        if (editor.IsPlaying)
            return;
        _isPointing = true;
        var key = (field, reference, editor.Document.Version);
        if (key == _pointed)
            return;
        _pointed = key;
        var world = new PalettePair(editor.Drawn.PaletteOpen, editor.Drawn.PaletteClosed);
        var regions = RegionPalettes.FromScene(editor.Scene, world, Load, isLenient: true, entity =>
        {
            var component = entity.Get<PaletteComponent>();
            if (!editor.Selection.Contains(entity.Id))
                return component;
            return field == "open" ? component with { Open = reference } : component with { Closed = reference };
        });
        // One that cannot be used is not drawn either once it is chosen.
        view.PreviewPalettes(regions.Problems.Any(problem => problem.Reference == reference) ? null : regions);
    }

    /// <summary>Call once per frame after the panels: ends the preview when nothing is pointed at any more, and tells the person about new problems.</summary>
    public void EndFrame()
    {
        if (!_isPointing && _pointed.Document >= 0)
        {
            _pointed = ("", "", -1);
            view.PreviewPalettes(null);
        }
        _isPointing = false;
        var key = (editor.Document.Version, editor.Palettes.Version, view.RegionPalettes);
        if (key == _cached)
            return;
        _cached = key;
        _looks.Clear();
        Version++;
        SayProblems();
    }

    /// <summary>Opens the palette file that does not fit in the text editor.</summary>
    public void OpenProblem(string region)
    {
#if DEBUG
        if (Of(region).ProblemFile is { } file)
            EditorLauncher.Open(Path.Combine(editor.AssetRoot, file), 1);
#endif
    }

    private Palette Load(string reference)
    {
        var info = editor.Palettes.Get(reference);
        return info.Palette ?? throw new FormatException(info.Error);
    }

    private void SayProblems()
    {
        var problems = view.RegionPalettes.Problems;
        var text = string.Join('、', problems.Select(problem => SceneNames.NameOf(problem.Region)).Distinct());
        if (text == _said)
            return;
        _said = text;
        if (text.Length > 0)
            editor.Say($"{text} 的调色板用不了，先显示世界默认的；原因见区域列表里的红点", isProblem: true);
    }

    private RegionPaletteLook Make(string region)
    {
        var component = new PaletteComponent();
        if (editor.Scene.Find(region) is { } entity && entity.Has<PaletteComponent>())
            component = entity.Get<PaletteComponent>();
        PaletteProblem? open = null;
        PaletteProblem? closed = null;
        foreach (var problem in view.RegionPalettes.Problems)
        {
            if (problem.Region != region)
                continue;
            if (problem.Field == "open")
                open = problem;
            else
                closed = problem;
        }
        // One problem is enough: the region then shows both palettes of the world.
        var isOwn = component.Open.Length > 0 && open == null && closed == null;
        var info = isOwn ? editor.Palettes.Get(component.Open) : PaletteInfo.Of(editor.Drawn.PaletteOpen);
        var file = (open ?? closed)?.Reference;
        return new RegionPaletteLook(info.Strip, info.Main, component.Open.Length == 0, Describe(open), Describe(closed), file is { Length: > 0 } && File.Exists(Path.Combine(editor.AssetRoot, file)) ? file : null);
    }

    private string? Describe(PaletteProblem? problem)
    {
        if (problem == null)
            return null;
        if (problem.Reference.Length == 0)
            return "填了闭态，就还要选开态";
        if (!File.Exists(Path.Combine(editor.AssetRoot, problem.Reference)))
            return $"找不到 {problem.Reference}";
        if (problem.Rows.Count == 0)
            return $"读不了这个文件：{problem.Message}";
        var text = new StringBuilder("行号的含义和世界默认的调色板不一致：");
        foreach (var (row, expected, found) in problem.Rows.Take(MostRows))
            text.Append($"\n第 {row} 行：世界默认是 {NameOf(expected)}，这份是 {NameOf(found)}");
        if (problem.Rows.Count > MostRows)
            text.Append($"\n还有 {problem.Rows.Count - MostRows} 行");
        return text.ToString();
    }

    private static string NameOf(string? row) => row == null ? "空的" : row.Replace("'", "").Replace(" (secondary)", "（副行）");
}

/// <summary>调色板: both palettes with their colors, the width of the transition as a bar; a palette pointed at in the list is previewed.</summary>
[Inspector(typeof(PaletteComponent))]
internal sealed class PaletteInspector : IInspector
{
    /// <summary>End of the bar (m); wider ones are typed.</summary>
    private const float WidestBar = 8f;

    public void Draw(InspectorContext inspector)
    {
        var regions = inspector.Editor.RegionPalettes;
        if (!inspector.Entity.Has<RegionComponent>())
        {
            inspector.Ui.Notice(UiTone.Warning, "调色板只对区域起作用，这个物体不是区域");
            inspector.Fields();
            return;
        }
        var look = regions.Of(inspector.Entity.Id);
        var component = inspector.Get<PaletteComponent>();
        if (inspector.Field("open", new InspectorField { Label = "开态", Empty = "世界默认", Error = look.OpenProblem }) is { } open)
            regions.Point("open", open);
        if (inspector.Field("closed", new InspectorField { Label = "闭态", Empty = component.Open.Length > 0 ? "同开态" : "世界默认", Error = look.ClosedProblem }) is { } closed)
            regions.Point("closed", closed);
        inspector.Field("blend", new InspectorField { Label = "过渡宽度", Range = new UiRange(0f, MathF.Max(WidestBar, component.Blend), "m", 1) });
    }
}
