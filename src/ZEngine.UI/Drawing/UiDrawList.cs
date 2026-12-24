using System.Numerics;
using System.Runtime.InteropServices;

namespace ZEngine.UI;

/// <summary>One quad as the shader reads it (<c>Shaders/ui.wgsl</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct UiQuad
{
    public const float Box = 0f;
    public const float Glyph = 1f;
    public const float Picture = 2f;

    public Vector4 Rect;
    public Vector4 Uv;
    public Vector4 Clip;

    /// <summary>Radius, border width, kind, blur.</summary>
    public Vector4 Shape;
    public Vector4 Color;
    public Vector4 Border;
}

/// <summary>The quads of one picture of the UI, back to front, in runs that use the same picture file.</summary>
internal sealed class UiDrawList
{
    private readonly List<UiQuad> _quads = [];
    private readonly List<(string Picture, int End)> _runs = [];
    private string _picture = "";

    public ReadOnlySpan<UiQuad> Quads => CollectionsMarshal.AsSpan(_quads);

    /// <summary>Runs with the picture they need (empty for none) and where they end in <see cref="Quads"/>.</summary>
    public List<(string Picture, int End)> Runs => _runs;

    /// <summary>Opacity of everything added from now on (a screen fading in).</summary>
    public float Opacity { get; set; } = 1f;

    public void Clear()
    {
        _quads.Clear();
        _runs.Clear();
        _picture = "";
        Opacity = 1f;
    }

    public void Box(in UiRect rect, in UiRect clip, Vector4 color, float radius, float borderWidth = 0f, Vector4 border = default)
    {
        if (color.W <= 0f && (borderWidth <= 0f || border.W <= 0f))
            return;
        Add("", new UiQuad { Rect = ToVector(rect), Clip = Edges(clip), Shape = new Vector4(radius, border.W > 0f ? borderWidth : 0f, UiQuad.Box, 0f), Color = color, Border = border });
    }

    public void Shadow(in UiRect rect, in UiRect clip, float radius, float blur) => Add("", new UiQuad { Rect = ToVector(rect), Clip = Edges(clip), Shape = new Vector4(radius, 0f, UiQuad.Box, blur), Color = new Vector4(0f, 0f, 0f, 0.55f) });

    /// <param name="uv">x, y, width, height in the atlas, 0..1.</param>
    public void Glyph(in UiRect rect, in UiRect clip, Vector4 uv, Vector4 color) => Add("", new UiQuad { Rect = ToVector(rect), Clip = Edges(clip), Uv = uv, Shape = new Vector4(0f, 0f, UiQuad.Glyph, 0f), Color = color });

    /// <param name="uv">x, y, width, height in the picture, 0..1.</param>
    public void Picture(string picture, in UiRect rect, in UiRect clip, Vector4 uv, Vector4 tint, float radius) => Add(picture, new UiQuad { Rect = ToVector(rect), Clip = Edges(clip), Uv = uv, Shape = new Vector4(radius, 0f, UiQuad.Picture, 0f), Color = tint });

    private void Add(string picture, UiQuad quad)
    {
        quad.Color.W *= Opacity;
        quad.Border.W *= Opacity;
        // Quads without a picture draw with any bound one, so they never end a run.
        if (picture.Length > 0 && _picture.Length > 0 && picture != _picture)
            _runs.Add((_picture, _quads.Count));
        if (picture.Length > 0)
            _picture = picture;
        _quads.Add(quad);
    }

    /// <summary>Call after the last quad.</summary>
    public void Finish()
    {
        if (_quads.Count > 0)
            _runs.Add((_picture, _quads.Count));
    }

    private static Vector4 ToVector(in UiRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    private static Vector4 Edges(in UiRect rect) => new(rect.X, rect.Y, rect.Right, rect.Bottom);
}
