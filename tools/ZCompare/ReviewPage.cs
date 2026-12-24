using System.Net;
using System.Text;

namespace ZCompare;

/// <summary>Outcome of one scene. Picture paths are relative to the output folder, with forward slashes.</summary>
internal sealed class SceneResult
{
    public const string Same = "same";
    public const string Differs = "differs";
    public const string New = "new";
    public const string Removed = "removed";
    public const string Failed = "failed";

    public required string Name { get; init; }

    public required string Status { get; set; }

    public Tolerance Tolerance { get; set; }

    public ImageDiffResult? Diff { get; set; }

    public string? CurrentPicture { get; set; }

    public string? ReferencePicture { get; set; }

    public string? DiffPicture { get; set; }

    /// <summary>Review notes shown on the scene card (definition or content changes).</summary>
    public List<string> Notes { get; } = [];
}

internal sealed record ReviewPageInput(string Branch, string Trunk, string ReferenceCommit, GpuIdentity Gpu, string Fingerprint, string CacheDirectory, IReadOnlyList<ReviewItem> Items, IReadOnlyList<SceneResult> Scenes);

/// <summary>
/// The one-page review (review.html): what a human must look at before the merge. Task of the page: go through every
/// item once and decide whether it is expected. So the items come first (text changes as one table, then one card per
/// scene with trunk picture, branch picture and difference side by side); scenes within tolerance are only named in
/// the footer; the approve command sits at the top and repeats nothing the reader has to work out.
/// </summary>
internal static class ReviewPage
{
    private static readonly Dictionary<string, string> _kindLabels = new()
    {
        [ReviewItem.ToleranceRaised] = "容差调大",
        [ReviewItem.SceneRemoved] = "删除场景",
        [ReviewItem.SceneChanged] = "场景内容改动",
        [ReviewItem.TunedChanged] = "@tuned 值变动",
    };

    private static readonly Dictionary<string, string> _statusLabels = new()
    {
        [SceneResult.Differs] = "超出容差",
        [SceneResult.New] = "新增",
        [SceneResult.Removed] = "已删除",
        [SceneResult.Same] = "容差内",
        [SceneResult.Failed] = "渲染失败",
    };

    public static string Render(ReviewPageInput input)
    {
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html>\n<html lang=\"zh-CN\">\n<head>\n<meta charset=\"utf-8\">\n<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
        html.Append($"<title>待核对 {input.Items.Count} 项 · {E(input.Branch)}</title>\n<style>{Style}</style>\n</head>\n<body>\n");

        var command = $"pwsh -NoProfile -File tools/gate.ps1 -Approve {input.Fingerprint}";
        html.Append($"<header class=\"top\">\n<h1>待核对 {input.Items.Count} 项</h1>\n");
        html.Append($"<p class=\"meta\">分支 <b>{E(input.Branch)}</b> 对比 {E(input.Trunk)} <code>{E(input.ReferenceCommit[..Math.Min(10, input.ReferenceCommit.Length)])}</code></p>\n");
        html.Append($"<div class=\"approve\"><span>全部符合预期后，在该分支的工作树里运行</span><code id=\"command\">{E(command)}</code><button type=\"button\" id=\"copy\">复制</button></div>\n</header>\n<main>\n");

        var textItems = input.Items.Where(item => _kindLabels.ContainsKey(item.Kind)).ToList();
        if (textItems.Count > 0)
        {
            html.Append($"<section>\n<h2>文本改动<span class=\"count\">{textItems.Count}</span></h2>\n<table>\n<thead><tr><th>类型</th><th>对象</th><th>改动</th></tr></thead>\n<tbody>\n");
            foreach (var item in textItems)
                html.Append($"<tr><td><span class=\"badge {item.Kind}\">{_kindLabels[item.Kind]}</span></td><td class=\"subject\">{E(item.Subject)}</td><td>{E(item.Detail)}</td></tr>\n");
            html.Append("</tbody>\n</table>\n</section>\n");
        }

        var shown = input.Scenes.Where(scene => scene.Status != SceneResult.Same || scene.Notes.Count > 0).ToList();
        if (shown.Count > 0)
        {
            html.Append($"<section>\n<h2>画面<span class=\"count\">{shown.Count}</span></h2>\n");
            foreach (var scene in shown)
                AppendScene(html, scene, input.Trunk);
            html.Append("</section>\n");
        }

        html.Append("</main>\n<footer>\n");
        var quiet = input.Scenes.Where(scene => scene.Status == SceneResult.Same && scene.Notes.Count == 0).Select(scene => scene.Name).ToList();
        if (quiet.Count > 0)
            html.Append($"<p>容差内通过、不用看的场景：{E(string.Join("、", quiet))}</p>\n");
        html.Append($"<p>显卡 {E(input.Gpu.Name)} · {E(input.Gpu.Backend)} · 驱动 {E(input.Gpu.Driver.Length > 0 ? input.Gpu.Driver : "未知")}　参照图缓存 <code>{E(input.CacheDirectory)}</code></p>\n</footer>\n");
        html.Append($"<script>{Script}</script>\n</body>\n</html>\n");
        return html.ToString();
    }

    private static void AppendScene(StringBuilder html, SceneResult scene, string trunk)
    {
        html.Append($"<article class=\"scene\">\n<div class=\"scene-head\"><h3>{E(scene.Name)}</h3><span class=\"badge {scene.Status}\">{_statusLabels[scene.Status]}</span>");
        if (scene.Diff is { SameSize: true } diff)
        {
            html.Append($"<span class=\"score\">差异像素 {TextReview.Percent(diff.Fraction)}（容差 {TextReview.Percent(scene.Tolerance.Pixels)}）　单通道最大偏差 {diff.MaxDelta}/255（容差 {scene.Tolerance.Channel}）");
            if (diff.DifferingPixels > 0)
                html.Append($"　差异区域 左上 ({diff.BoxX}, {diff.BoxY})，{diff.BoxWidth}×{diff.BoxHeight}");
            html.Append("</span>");
        }
        else if (scene.Diff != null)
        {
            html.Append("<span class=\"score\">两张图尺寸不同，无法逐像素比对</span>");
        }
        html.Append("</div>\n");
        foreach (var note in scene.Notes)
            html.Append($"<p class=\"note\">{E(note)}</p>\n");
        if (scene.Status == SceneResult.New)
            html.Append($"<p class=\"note\">{E(trunk)} 上没有这个场景，没有参照图。</p>\n");
        html.Append("<div class=\"shots\">\n");
        var canBlink = scene.ReferencePicture != null && scene.CurrentPicture != null && scene.Diff is { SameSize: true };
        if (scene.ReferencePicture != null)
            AppendFigure(html, scene.ReferencePicture, $"{trunk}（参照）", null);
        if (scene.CurrentPicture != null)
            AppendFigure(html, scene.CurrentPicture, "分支", canBlink ? scene.ReferencePicture : null);
        if (scene.DiffPicture != null)
            AppendFigure(html, scene.DiffPicture, "差异（洋红处超出容差）", null);
        html.Append("</div>\n</article>\n");
    }

    private static void AppendFigure(StringBuilder html, string picture, string caption, string? blinkWith)
    {
        html.Append("<figure>");
        if (blinkWith != null)
            html.Append($"<img class=\"blink\" src=\"{E(picture)}\" data-a=\"{E(picture)}\" data-b=\"{E(blinkWith)}\" alt=\"{E(caption)}\" title=\"点击在分支和参照之间切换\">");
        else
            html.Append($"<img src=\"{E(picture)}\" alt=\"{E(caption)}\">");
        html.Append($"<figcaption><span class=\"caption\">{E(caption)}</span>");
        if (blinkWith != null)
            html.Append("<span class=\"hint\">点击图片切换新旧</span>");
        html.Append($"<a href=\"{E(picture)}\" target=\"_blank\">原图</a></figcaption></figure>\n");
    }

    private static string E(string text) => WebUtility.HtmlEncode(text);

    private const string Style = """

        :root { --bg: #f4f5f7; --surface: #ffffff; --text: #1d2129; --muted: #5a6372; --border: #d9dde4; --code: #eceff3;
          --warn: #8a4b00; --warn-bg: #fdf0d9; --info: #0b5cab; --info-bg: #e2eefb; --bad: #a3231c; --bad-bg: #fbe4e2; --note: #5b3a9b; --note-bg: #ece6f8; --ok: #26633a; --ok-bg: #e1f2e6; }
        @media (prefers-color-scheme: dark) {
          :root { --bg: #15171b; --surface: #1e2127; --text: #e4e7ec; --muted: #a0a8b5; --border: #343942; --code: #2a2e36;
            --warn: #f2c078; --warn-bg: #3d2f14; --info: #8dbff5; --info-bg: #17304d; --bad: #f3a19b; --bad-bg: #472120; --note: #c5b0f0; --note-bg: #30264a; --ok: #9bd3ab; --ok-bg: #1d3a26; }
        }
        * { box-sizing: border-box; }
        body { margin: 0; background: var(--bg); color: var(--text); font: 14px/1.55 "Segoe UI", "Microsoft YaHei UI", system-ui, sans-serif; }
        .top, main, footer { max-width: 1680px; margin: 0 auto; padding: 0 24px; }
        .top { padding-top: 28px; }
        h1 { margin: 0 0 4px; font-size: 24px; font-weight: 600; }
        h2 { margin: 36px 0 12px; font-size: 17px; font-weight: 600; }
        h3 { margin: 0; font-size: 15px; font-weight: 600; }
        .meta { margin: 0 0 16px; color: var(--muted); }
        .meta b { color: var(--text); font-weight: 600; }
        code { padding: 1px 6px; border-radius: 4px; background: var(--code); font: 13px/1.5 "Cascadia Mono", Consolas, monospace; overflow-wrap: anywhere; }
        .approve { display: flex; flex-wrap: wrap; align-items: center; gap: 8px 12px; padding: 12px 16px; border-radius: 8px; background: var(--surface); border: 1px solid var(--border); }
        .approve span { color: var(--muted); }
        .approve code { padding: 4px 8px; }
        button { min-height: 30px; padding: 4px 14px; border: 1px solid var(--border); border-radius: 6px; background: var(--bg); color: var(--text); font: inherit; cursor: pointer; }
        button:hover { border-color: var(--muted); }
        button:focus-visible, img.blink:focus-visible { outline: 2px solid var(--info); outline-offset: 2px; }
        .count { margin-left: 8px; color: var(--muted); font-weight: 400; }
        table { width: 100%; border-collapse: collapse; background: var(--surface); border: 1px solid var(--border); border-radius: 8px; }
        th, td { padding: 8px 14px; text-align: left; vertical-align: top; border-top: 1px solid var(--border); overflow-wrap: anywhere; }
        thead th { border-top: 0; color: var(--muted); font-size: 12px; font-weight: 600; }
        td:first-child { white-space: nowrap; }
        .subject { font-family: "Cascadia Mono", Consolas, monospace; font-size: 13px; }
        .badge { display: inline-block; padding: 1px 9px; border-radius: 10px; font-size: 12px; font-weight: 600; white-space: nowrap; }
        .badge.differs, .badge.tuned-changed { color: var(--warn); background: var(--warn-bg); }
        .badge.new { color: var(--info); background: var(--info-bg); }
        .badge.removed, .badge.scene-removed, .badge.tolerance-raised, .badge.failed { color: var(--bad); background: var(--bad-bg); }
        .badge.scene-changed { color: var(--note); background: var(--note-bg); }
        .badge.same { color: var(--ok); background: var(--ok-bg); }
        .scene { margin-bottom: 20px; padding: 16px; background: var(--surface); border: 1px solid var(--border); border-radius: 8px; }
        .scene-head { display: flex; flex-wrap: wrap; align-items: baseline; gap: 6px 12px; margin-bottom: 10px; }
        .score { color: var(--muted); font-size: 13px; }
        .note { margin: 0 0 10px; color: var(--muted); overflow-wrap: anywhere; }
        .shots { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 12px; }
        @media (max-width: 900px) { .shots { grid-template-columns: minmax(0, 1fr); } }
        figure { margin: 0; min-width: 0; }
        figure img { display: block; width: 100%; height: auto; border: 1px solid var(--border); border-radius: 4px; background: #000; }
        img.blink { cursor: pointer; }
        figcaption { display: flex; flex-wrap: wrap; gap: 4px 12px; margin-top: 6px; font-size: 13px; }
        .caption { font-weight: 600; }
        .hint { color: var(--muted); }
        figcaption a { margin-left: auto; color: var(--info); }
        footer { padding-top: 12px; padding-bottom: 40px; color: var(--muted); font-size: 13px; }
        footer p { margin: 6px 0; }

        """;

    private const string Script = """

        document.getElementById('copy').addEventListener('click', async event => {
          await navigator.clipboard.writeText(document.getElementById('command').textContent);
          event.target.textContent = '已复制';
          setTimeout(() => { event.target.textContent = '复制'; }, 1500);
        });
        for (const image of document.querySelectorAll('img.blink')) {
          image.tabIndex = 0;
          const caption = image.parentElement.querySelector('.caption');
          const branch = caption.textContent;
          const toggle = () => {
            const showsReference = image.getAttribute('src') === image.dataset.b;
            image.setAttribute('src', showsReference ? image.dataset.a : image.dataset.b);
            caption.textContent = showsReference ? branch : '参照（同一位置，再点切回分支）';
          };
          image.addEventListener('click', toggle);
          image.addEventListener('keydown', event => { if (event.key === ' ' || event.key === 'Enter') { event.preventDefault(); toggle(); } });
        }

        """;
}
