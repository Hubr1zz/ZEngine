using ZEngine.Editor;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>The viewport's overlays frame by frame without a window: only those switched on are drawn, and asking costs no memory.</summary>
public sealed class OverlayLayerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("zengine-overlays-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void IdleFramesDrawWhatIsSwitchedOnAndAllocateNothing()
    {
        var path = Path.Combine(_folder, "room.scene");
        var editor = new EditorContext(null!, SceneDocument.CreateNew(path, TestScenes.Registry, _folder), new EditorCamera(default));
        var local = new EditorLocalState(_folder);
        var extensions = new EditorExtensions();
        var (on, off) = (new Counter(), new Counter());
        extensions.AddOverlay("on", "开", true, on);
        extensions.AddOverlay("off", "关", false, off);
        foreach (var overlay in extensions.Overlays)
            local.SetDefaultOpen(overlay.OpenKey, overlay.Open);
        var layer = new OverlayLayer(editor, local);
        layer.Draw(null!, extensions.Overlays); // the keys are made once
        const int frames = 100;
        Assert.Equal(0.0, ManagedAllocation.PerFrame(frames, _ => layer.Draw(null!, extensions.Overlays)));
        Assert.True(on.Draws > frames, "the overlay that is on was not in the measurement");
        Assert.Equal(0, off.Draws);
    }

    private sealed class Counter : EditorOverlay
    {
        public int Draws { get; private set; }

        public override void Draw(EditorContext editor, OverlayContext overlay) => Draws++;
    }
}
