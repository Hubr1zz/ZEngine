using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using ZEngine.Core;

namespace ZCompare;

/// <summary>
/// One thing a human must look at before the merge. <see cref="Token"/> is what the approval fingerprint is made of:
/// the text for text changes, the hash of the branch picture for pictures (not the score, which moves with the trunk).
/// <see cref="Tolerance"/> is set for pictures only: how far a later picture may be from the approved one (<see cref="ReviewStore"/>).
/// </summary>
[method: JsonConstructor]
internal sealed record ReviewItem(string Kind, string Subject, string Detail, string Token, Tolerance? Tolerance = null)
{
    public const string PictureDiffers = "picture-differs";
    public const string SceneNew = "scene-new";
    public const string SceneRemoved = "scene-removed";
    public const string SceneChanged = "scene-changed";
    public const string ToleranceRaised = "tolerance-raised";
    public const string TunedChanged = "tuned-changed";

    public ReviewItem(string kind, string subject, string detail) : this(kind, subject, detail, detail)
    {
    }

    /// <summary>Stable id of a set of review items: equal sets of kind, subject and token give the same value.</summary>
    public static string Fingerprint(IEnumerable<ReviewItem> items)
    {
        var lines = items.Select(Line).Order(StringComparer.Ordinal);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))))[..16];

        static string Line(ReviewItem item)
        {
            var line = $"{item.Kind}\t{item.Subject}\t{item.Token}";
            return item.Tolerance is { } tolerance ? $"{line}\t{tolerance.Channel}\t{TextReview.Number(tolerance.Pixels)}" : line;
        }
    }
}

/// <summary>Text changes that weaken the picture tests or touch values a human tuned (D19). Pure functions of both texts.</summary>
internal static class TextReview
{
    /// <summary>Raised tolerances, scenes removed from the manifest and scenes whose definition fields changed.</summary>
    public static List<ReviewItem> ManifestChanges(SceneManifest reference, SceneManifest current)
    {
        var items = new List<ReviewItem>();
        AddRaised(items, "全部场景", reference.Default, current.Default);
        foreach (var old in reference.Scenes)
        {
            var scene = current.Find(old.Name);
            if (scene == null)
            {
                items.Add(new ReviewItem(ReviewItem.SceneRemoved, old.Name, "场景从清单里删除"));
                continue;
            }
            if (old.ChannelOverride != scene.ChannelOverride || old.PixelsOverride != scene.PixelsOverride)
                AddRaised(items, old.Name, reference.ToleranceFor(old), current.ToleranceFor(scene));
            var changes = SceneSpec.DefinitionFields.Where(field => old.Fields[field] != scene.Fields[field]).Select(field => $"{field}：{old.Fields[field]} → {scene.Fields[field]}").ToList();
            if (changes.Count > 0)
                items.Add(new ReviewItem(ReviewItem.SceneChanged, old.Name, "清单定义改动　" + string.Join("；", changes)));
        }
        return items;
    }

    private static void AddRaised(List<ReviewItem> items, string subject, Tolerance old, Tolerance now)
    {
        var changes = new List<string>();
        if (now.Channel > old.Channel)
            changes.Add($"单通道容差 {old.Channel} → {now.Channel}");
        if (now.Pixels > old.Pixels)
            changes.Add($"像素占比容差 {Number(old.Pixels)} → {Number(now.Pixels)}");
        if (changes.Count > 0)
            items.Add(new ReviewItem(ReviewItem.ToleranceRaised, subject, string.Join("；", changes)));
    }

    /// <summary>Changed content files of a scene (from git), as one review item.</summary>
    public static ReviewItem ContentChanged(string scene, IReadOnlyList<string> files) => new(ReviewItem.SceneChanged, scene, "内容文件改动　" + string.Join("、", files));

    /// <summary>
    /// D19: for every line of the trunk file that carries @tuned, reports a changed value, a deleted line or a removed
    /// mark. <paramref name="currentText"/> is null when the branch deleted the file.
    /// </summary>
    public static List<ReviewItem> TunedChanges(string path, string referenceText, string? currentText)
    {
        var items = new List<ReviewItem>();
        if (!ParamFile.TryParse(referenceText, out var reference, out _) || reference.TunedKeys.Count == 0)
            return items;
        var current = ParamFile.Empty;
        if (currentText != null && !ParamFile.TryParse(currentText, out current, out var error))
        {
            items.Add(new ReviewItem(ReviewItem.TunedChanged, path, $"文件无法解析（{error}），其中 {reference.TunedKeys.Count} 个 @tuned 值无法核对"));
            return items;
        }
        foreach (var key in reference.TunedKeys.Order(StringComparer.Ordinal))
        {
            reference.TryGetString(key, out var oldValue);
            var subject = $"{path}　{key}";
            if (currentText == null)
            {
                items.Add(new ReviewItem(ReviewItem.TunedChanged, subject, $"文件被删除（原值 {oldValue}）"));
                continue;
            }
            if (!current.TryGetString(key, out var newValue))
            {
                items.Add(new ReviewItem(ReviewItem.TunedChanged, subject, $"行被删除（原值 {oldValue}）"));
                continue;
            }
            var changes = new List<string>();
            if (newValue != oldValue)
                changes.Add($"值 {oldValue} → {newValue}");
            if (!current.IsTuned(key))
                changes.Add("@tuned 标记被去掉");
            if (changes.Count > 0)
                items.Add(new ReviewItem(ReviewItem.TunedChanged, subject, string.Join("；", changes)));
        }
        return items;
    }

    public static string Number(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);

    public static string Percent(double fraction) => (fraction * 100).ToString("0.####", CultureInfo.InvariantCulture) + "%";
}
