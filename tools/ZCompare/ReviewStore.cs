using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ZCompare;

[JsonSerializable(typeof(List<ReviewItem>))]
internal sealed partial class ReviewJson : JsonSerializerContext;

/// <summary>Whether an approval still covers what needs review now, and why (or why not).</summary>
internal sealed record ApprovalResult(bool Holds, string Reason);

/// <summary>
/// What a human saw on a review page: its items and branch pictures, kept per fingerprint under
/// <c>&lt;cache&gt;/_reviews/&lt;fingerprint&gt;/</c>. A later run compares with these, so an approval survives pictures
/// that change a little from run to run (grass, particles) but never drifts away from the picture that was approved.
/// </summary>
internal sealed partial class ReviewStore(string cacheDirectory)
{
    private const string ItemsFile = "items.json";

    [GeneratedRegex("^[0-9a-f]{16}$")]
    private static partial Regex FingerprintPattern();

    private string DirectoryFor(string fingerprint) => Path.Combine(cacheDirectory, "_reviews", fingerprint);

    /// <param name="pictures">The branch picture (PNG file) of every picture item, by scene name.</param>
    public void Save(string fingerprint, IReadOnlyList<ReviewItem> items, IReadOnlyDictionary<string, string> pictures)
    {
        var final = DirectoryFor(fingerprint);
        if (Directory.Exists(final))
            return;
        var work = $"{final}.{Guid.NewGuid():N}";
        Directory.CreateDirectory(work);
        foreach (var item in items.Where(item => item.Tolerance != null))
            File.Copy(pictures[item.Subject], PicturePath(work, item.Subject));
        File.WriteAllText(Path.Combine(work, ItemsFile), JsonSerializer.Serialize(items.ToList(), ReviewJson.Default.ListReviewItem));
        try
        {
            Directory.Move(work, final);
        }
        catch (IOException) when (Directory.Exists(final))
        {
            // another check saved the same review first
            Directory.Delete(work, true);
        }
    }

    /// <summary>
    /// The approval holds when the same things need review: text changes word for word, pictures within the scene's
    /// tolerance of the approved picture (the stricter one if the tolerance changed since).
    /// </summary>
    public ApprovalResult Check(string approved, IReadOnlyList<ReviewItem> items, IReadOnlyDictionary<string, string> pictures)
    {
        if (approved == ReviewItem.Fingerprint(items))
            return new ApprovalResult(true, "nothing changed since the approval");
        var directory = DirectoryFor(approved);
        if (!FingerprintPattern().IsMatch(approved) || !File.Exists(Path.Combine(directory, ItemsFile)))
            return new ApprovalResult(false, $"no review page with the fingerprint {approved} is known");
        var seen = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(directory, ItemsFile)), ReviewJson.Default.ListReviewItem) ?? [];
        if (ReviewItem.Fingerprint(seen) != approved)
            return new ApprovalResult(false, $"the saved review {directory} is damaged");

        var seenKeys = seen.Select(Key).ToHashSet();
        var keys = items.Select(Key).ToHashSet();
        if (keys.Except(seenKeys).FirstOrDefault() is { } added)
            return new ApprovalResult(false, $"not on the approved page: {added.Replace('\t', ' ')}");
        if (seenKeys.Except(keys).FirstOrDefault() is { } gone)
            return new ApprovalResult(false, $"on the approved page but not any more: {gone.Replace('\t', ' ')}");

        var notes = new List<string>();
        foreach (var item in items.Where(item => item.Tolerance != null))
        {
            var old = seen.First(candidate => Key(candidate) == Key(item));
            var oldPicture = Picture.Load(PicturePath(directory, item.Subject));
            if (oldPicture.PixelHash() != old.Token)
                return new ApprovalResult(false, $"the saved picture of {item.Subject} in {directory} is damaged");
            var tolerance = Tolerance.Stricter(old.Tolerance!.Value, item.Tolerance!.Value);
            var diff = ImageDiff.Compare(oldPicture, Picture.Load(pictures[item.Subject]), tolerance.Channel, out _);
            var score = diff.SameSize ? $"{TextReview.Percent(diff.Fraction)} of the pixels differ from the approved picture (tolerance {TextReview.Percent(tolerance.Pixels)})" : "the size of the picture changed";
            if (!diff.Within(tolerance))
                return new ApprovalResult(false, $"{item.Subject}: {score}");
            notes.Add($"{item.Subject}: {score}");
        }
        return new ApprovalResult(true, string.Join("; ", notes));
    }

    // Pictures match by scene and are compared by their pixels; anything else has to be the same text.
    private static string Key(ReviewItem item) => item.Tolerance != null ? $"{item.Kind}\t{item.Subject}" : $"{item.Kind}\t{item.Subject}\t{item.Token}";

    private static string PicturePath(string directory, string scene) => Path.Combine(directory, scene + ".png");
}
