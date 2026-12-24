using System.Numerics;
using StbImageSharp;

namespace ZEngine.UI;

/// <summary>Pictures named by <c>.ui</c> files, read once; a missing one is told once and shows as nothing.</summary>
public sealed class UiImages
{
    private readonly string? _root;
    private readonly TextWriter _log;
    private readonly Dictionary<string, Picture?> _pictures = new(StringComparer.Ordinal);

    internal sealed record Picture(int Width, int Height, byte[] Rgba);

    /// <param name="root">Folder the names are relative to (the repository root).</param>
    public UiImages(string? root, TextWriter log)
    {
        _root = root;
        _log = log;
    }

    /// <summary>Size in pixels; zero when the file cannot be read.</summary>
    public Vector2 SizeOf(string name) => Find(name) is { } picture ? new Vector2(picture.Width, picture.Height) : Vector2.Zero;

    internal Picture? Find(string name)
    {
        if (_pictures.TryGetValue(name, out var picture))
            return picture;
        try
        {
            using var stream = File.OpenRead(Path.Combine(_root ?? "", name));
            var image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
            picture = new Picture(image.Width, image.Height, image.Data);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.WriteLine($"ui: picture {name} cannot be read: {e.Message}");
        }
        _pictures[name] = picture;
        return picture;
    }
}
