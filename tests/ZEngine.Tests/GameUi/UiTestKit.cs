using System.Numerics;
using ZEngine.UI;

namespace ZEngine.Tests.GameUi;

/// <summary>Fonts without a font: every character is as wide as the size (Latin ones half), a line is 1.5 sizes high.</summary>
internal sealed class FixedFonts : IUiFonts
{
    public float Advance(bool strong, int size, int rune, int previous) => rune < 0x2E80 ? size / 2f : size;

    public float LineHeight(bool strong, int size) => size * 1.5f;

    public void Use(UiStyle style)
    {
    }
}

/// <summary>A folder with screens, the engine's own behind it, and a system that shows them.</summary>
internal sealed class UiBench : IDisposable
{
    public UiBench()
    {
        Settings = PlayerSettings.Create();
        Screens = new UiScreens(new UiFolder(Folder, "ui"), null, Settings, (path, error) => Told.Add((path, error)));
        System = new UiSystem(Screens, new FixedFonts(), _ => new Vector2(64f, 32f));
    }

    public string Folder { get; } = Directory.CreateTempSubdirectory("zengine-ui-").FullName;

    public List<(string Path, string? Error)> Told { get; } = [];

    public UiSettings Settings { get; }

    public UiScreens Screens { get; }

    public UiSystem System { get; }

    public int Width { get; set; } = 1000;

    public int Height { get; set; } = 800;

    public float Scale { get; set; } = 1f;

    public void Write(string name, string text)
    {
        var path = Path.Combine(Folder, name);
        var before = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, text);
        // File times are coarse on some disks; an edit has to be newer.
        if (File.GetLastWriteTimeUtc(path) <= before)
            File.SetLastWriteTimeUtc(path, before.AddSeconds(2));
    }

    /// <summary>Opens a screen from text and lays it out.</summary>
    public UiScreen Open(string text)
    {
        Write("test.ui", text);
        Assert.True(System.Open("test"), System.Notice);
        Frame();
        return System.Current!;
    }

    public void Frame(UiFrameInput input = default, float seconds = 0.016f) => System.Update(input, Width, Height, Scale, seconds);

    /// <summary>One frame with a button down, one without.</summary>
    public void Press(UiButtons button)
    {
        Frame(new UiFrameInput(button, button, default, false, false, false, 0f));
        Frame();
    }

    public void Click(Vector2 at)
    {
        Frame(new UiFrameInput(0, 0, at, true, true, true, 0f));
        Frame(new UiFrameInput(0, 0, at, false, false, false, 0f));
    }

    public UiRect Rect(string control) => System.Current!.Find(control)!.Rect;

    public string Focused => System.Current!.Focused!.Name;

    public void Dispose() => Directory.Delete(Folder, true);
}
