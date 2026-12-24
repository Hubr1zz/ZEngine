using System.Numerics;
using ZEngine.Render;
using ZEngine.UI;
using ZEngine.WebGPU;

namespace ZEngine.Tests.GameUi;

/// <summary>The UI pass on the GPU, with the fonts of this computer.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class UiRendererTests
{
    private const int Width = 640;
    private const int Height = 480;

    /// <summary>A renderer with its own system; owned by the headless run it is given to.</summary>
    private sealed class Host : IFrameUi, IDisposable
    {
        private readonly UiFonts _fonts = new(null, TextWriter.Null);

        public Host(GpuDevice gpu, WGPUTextureFormat format, string? screen)
        {
            var images = new UiImages(null, TextWriter.Null);
            System = new UiSystem(new UiScreens(null, null, PlayerSettings.Create(), (_, _) => { }), _fonts, images.SizeOf);
            Renderer = new UiRenderer(gpu, format, _fonts, images) { Source = System };
            if (screen != null)
                System.Show(System.Screens.Open(screen), Width, Height, 1f);
        }

        public UiSystem System { get; }

        public UiRenderer Renderer { get; }

        public bool IsVisible => Renderer.IsVisible;

        public void Encode(WGPUCommandEncoderImpl* encoder, RenderTarget target, WGPUPassTimestampWrites* timestamps) => Renderer.Encode(encoder, target, timestamps);

        public void Dispose()
        {
            Renderer.Dispose();
            _fonts.Dispose();
        }
    }

    private static byte[] Render(Func<GpuDevice, WGPUTextureFormat, IFrameUi>? ui)
    {
        Assert.True(BuiltinScenes.TryCreate("shadowbox", out var scene));
        var result = Headless.Render(scene, Width, Height, log: TextWriter.Null, createUi: ui);
        Assert.Equal(0, result.GpuErrors);
        return result.Pixels;
    }

    [Fact]
    public void ClosedMenusLeaveThePictureAloneAndOpenOnesAreInIt()
    {
        var plain = Render(null);
        Assert.Equal(plain, Render((gpu, format) => new Host(gpu, format, null)));
        var rect = default(UiRect);
        var menu = Render((gpu, format) =>
        {
            var host = new Host(gpu, format, "pause");
            rect = host.System.Current!.Find("resume")!.Rect;
            return host;
        });
        // The focused button: its fill near the left edge, then darker text somewhere in it.
        var fill = Pixel(menu, (int)rect.X + 6, (int)rect.Center.Y);
        Assert.Equal(new Vector3(0x74, 0xa5, 0xde), fill);
        var text = Enumerable.Range((int)rect.X + 16, 36).Select(x => Pixel(menu, x, (int)rect.Center.Y).X).Min();
        Assert.True(text < 0x40, $"darkest pixel of the label is {text}");
        // Outside the panel the picture is only darkened.
        Assert.True(Pixel(menu, 5, 470).X < Pixel(plain, 5, 470).X);
    }

    [Fact]
    public void AnUnchangedPictureIsDrawnWithoutAllocating()
    {
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Width, Height);
        using var host = new Host(gpu, target.Format, "settings");
        Assert.True(target.Acquire());
        for (var i = 0; i < 5; i++)
        {
            var encoder = WGPU.DeviceCreateCommandEncoder(gpu.Device, null);
            host.Renderer.Draw(encoder, target.CurrentView, Width, Height, host.System);
            var commands = WGPU.CommandEncoderFinish(encoder, null);
            WGPU.CommandEncoderRelease(encoder);
            WGPU.QueueSubmit(gpu.Queue, 1, &commands);
            WGPU.CommandBufferRelease(commands);
        }
        Assert.Equal(0, host.Renderer.LastAllocation);
        Assert.Equal(0, gpu.ErrorCount);
    }

    [Fact]
    public void GlyphsComeFromTheFirstFontThatHasThem()
    {
        using var fonts = new UiFonts(null, TextWriter.Null);
        fonts.Use(UiStyle.CreateDefault());
        foreach (var rune in "设置AZ09%×…")
        {
            var glyph = fonts.Glyph(false, 18, rune);
            Assert.True(glyph.Width > 0 && glyph.Height > 0, $"'{rune}' has no picture");
            Assert.True(glyph.Advance > 0);
        }
        Assert.Equal(0, fonts.Glyph(false, 18, ' ').Width);
        Assert.True(fonts.Glyph(false, 18, ' ').Advance > 0);
    }

    private static Vector3 Pixel(byte[] pixels, int x, int y)
    {
        var at = (y * Width + x) * 4;
        return new Vector3(pixels[at], pixels[at + 1], pixels[at + 2]);
    }
}
