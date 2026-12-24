using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace ZEngine.Tools.Kit;

/// <summary>
/// Text argument of the kit: a string, or an interpolated string written straight into a per-frame UTF-8 buffer, so
/// <c>ui.Muted($"tick {tick}")</c> allocates nothing. Numbers are formatted culture invariant. Only valid until the next
/// frame; UI thread only. The typed overloads avoid boxing in unoptimized builds, the only ones with the tool UI.
/// </summary>
[InterpolatedStringHandler]
public unsafe ref struct UiText
{
    private const int InitialArena = 64 * 1024;

    private static readonly byte[] _empty = GC.AllocateArray<byte>(1, pinned: true);
    private static byte[] _arena = GC.AllocateUninitializedArray<byte>(InitialArena, pinned: true);
    private static int _used;

    private byte[]? _buffer;
    private int _start;
    private int _length;

    public UiText(int literalLength, int formattedCount)
    {
        _ = literalLength + formattedCount;
        Begin();
    }

    /// <summary>The bytes without the terminating zero.</summary>
    internal readonly ReadOnlySpan<byte> Utf8 => new(_buffer ?? _empty, _start, _length);

    /// <summary>The zero-terminated bytes for native calls; the buffers are pinned, so it stays valid for the frame.</summary>
    internal readonly byte* Pointer => (byte*)Unsafe.AsPointer(ref (_buffer ?? _empty)[_start]);

    internal readonly int Length => _length;

    public readonly bool IsEmpty => _length == 0;

    public static implicit operator UiText(string? text)
    {
        var result = new UiText(0, 0);
        result.AppendFormatted(text);
        return result;
    }

    internal static UiText FromUtf8(ReadOnlySpan<byte> text)
    {
        var result = new UiText(0, 0);
        result.AppendUtf8(text);
        return result;
    }

    /// <summary>Forgets the texts of the last frame.</summary>
    internal static void NextFrame() => _used = 0;

    public void AppendLiteral(string text) => AppendFormatted(text.AsSpan());

    public void AppendFormatted(string? text) => AppendFormatted(text.AsSpan());

    public void AppendFormatted(scoped ReadOnlySpan<char> text)
    {
        Reserve(Encoding.UTF8.GetMaxByteCount(text.Length));
        Commit(Encoding.UTF8.GetBytes(text, Tail));
    }

    public void AppendFormatted(char value) => AppendFormatted(new ReadOnlySpan<char>(in value));

    public void AppendFormatted(int value, string? format = null) => AppendFormatted((long)value, format);

    public void AppendFormatted(long value, string? format = null)
    {
        Reserve(64);
        if (value.TryFormat(Tail, out var written, format, CultureInfo.InvariantCulture))
            Commit(written);
    }

    public void AppendFormatted(float value, string? format = null)
    {
        Reserve(128);
        if (value.TryFormat(Tail, out var written, format, CultureInfo.InvariantCulture))
            Commit(written);
    }

    public void AppendFormatted(double value, string? format = null)
    {
        Reserve(128);
        if (value.TryFormat(Tail, out var written, format, CultureInfo.InvariantCulture))
            Commit(written);
    }

    public void AppendFormatted(DateTime value, string? format = null)
    {
        Reserve(64);
        if (value.TryFormat(Tail, out var written, format, CultureInfo.InvariantCulture))
            Commit(written);
    }

    /// <summary>Embeds another kit text.</summary>
    public void AppendFormatted(scoped UiText text) => AppendUtf8(text.Utf8);

    private readonly Span<byte> Tail => _buffer!.AsSpan(_start + _length, _buffer!.Length - _start - _length - 1);

    private void AppendUtf8(scoped ReadOnlySpan<byte> text)
    {
        Reserve(text.Length);
        text.CopyTo(Tail);
        Commit(text.Length);
    }

    private void Begin()
    {
        if (_used + 1 >= _arena.Length)
            Grow(1);
        _buffer = _arena;
        _start = _used;
        _length = 0;
        Commit(0);
    }

    /// <summary>Makes room for more bytes; moves the text when another one was started after it or the arena is full.</summary>
    private void Reserve(int bytes)
    {
        if (_buffer == null)
            Begin();
        var last = _buffer == _arena && _used == _start + _length + 1;
        if (last && _used + bytes < _arena.Length)
            return;
        var old = new ReadOnlySpan<byte>(_buffer, _start, _length);
        if (_used + _length + bytes + 1 >= _arena.Length)
            Grow(_length + bytes + 1);
        old.CopyTo(_arena.AsSpan(_used));
        _buffer = _arena;
        _start = _used;
        _used = _start + _length + 1;
    }

    private void Commit(int bytes)
    {
        _length += bytes;
        _buffer![_start + _length] = 0;
        _used = _start + _length + 1;
    }

    /// <summary>Starts a larger arena; texts in the old one keep it alive as long as they need it.</summary>
    private static void Grow(int bytes)
    {
        _arena = GC.AllocateUninitializedArray<byte>(Math.Max(_arena.Length * 2, bytes * 2), pinned: true);
        _used = 0;
    }
}
