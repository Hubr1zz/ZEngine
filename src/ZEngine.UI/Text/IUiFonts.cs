namespace ZEngine.UI;

/// <summary>Text measures the layout needs; all in pixels. <see cref="UiFonts"/> is the real one, tests bring a fixed one.</summary>
public interface IUiFonts
{
    /// <summary>How far the pen moves over <paramref name="rune"/> when it follows <paramref name="previous"/> (0 at the start), kerning included.</summary>
    float Advance(bool strong, int size, int rune, int previous);

    /// <summary>Distance between lines.</summary>
    float LineHeight(bool strong, int size);

    /// <summary>Takes the fonts a style names (at the start, and when the style was edited).</summary>
    void Use(UiStyle style);
}
