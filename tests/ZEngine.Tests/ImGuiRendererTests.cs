using System.Numerics;
using Hexa.NET.ImGui;
using ZEngine.Render;
using ZEngine.Tools;
using ZEngine.Tools.Kit;
using ZEngine.WebGPU;

namespace ZEngine.Tests;

/// <summary>The C# wgpu ImGui backend draws a frame (font atlas created on demand) into an offscreen texture.</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class ImGuiRendererTests
{
    private const int Size = 128;

    [Fact]
    public void WindowWithChineseTextDrawsPixels()
    {
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Size, Size);
        using var readback = new Readback(gpu, Size, Size);
        var context = ImGuiSetup.CreateContext(UiTheme.Default, 1f, TextWriter.Null, out _);
        try
        {
            using var renderer = new ImGuiRenderer(gpu, target.Format);
            var io = ImGui.GetIO();
            io.DisplaySize = new Vector2(Size, Size);
            io.DeltaTime = 1f / 60f;
            // The first frame only measures an auto-sized window; the second one draws it.
            for (var frame = 0; frame < 2; frame++)
            {
                ImGui.NewFrame();
                ImGui.SetNextWindowPos(new Vector2(8, 8));
                ImGui.SetNextWindowSize(new Vector2(100, 60));
                ImGui.Begin("测试");
                ImGui.TextUnformatted("调参 tuned");
                ImGui.End();
                ImGui.Render();
            }
            renderer.Submit(ImGui.GetDrawData());
            Assert.True(target.Acquire());
            var encoder = WGPU.DeviceCreateCommandEncoder(gpu.Device, null);
            renderer.Encode(encoder, target);
            readback.EncodeCopy(encoder, target.CurrentTexture);
            var commands = WGPU.CommandEncoderFinish(encoder, null);
            WGPU.CommandEncoderRelease(encoder);
            WGPU.QueueSubmit(gpu.Queue, 1, &commands);
            WGPU.CommandBufferRelease(commands);
            target.EndFrame();
            readback.Read(target.IsBgra);
            Assert.Equal(0, gpu.ErrorCount);
            Assert.True(renderer.TextureCount >= 1, "no font atlas texture was created");
            renderer.DestroyContextTextures();
            Assert.Equal(0, renderer.TextureCount);
        }
        finally
        {
            ImGui.DestroyContext(context);
        }

        var pixels = readback.Pixels;
        var drawn = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] + pixels[i + 1] + pixels[i + 2] > 0)
                drawn++;
        }
        Assert.True(drawn > 1000, $"only {drawn} non-background pixels");
        // Outside the 100 x 60 window at (8, 8) the target keeps its cleared contents.
        Assert.Equal(0, pixels[((Size - 1) * Size + Size - 1) * 4 + 3]);
    }

    /// <summary>A panel image (the feedback panel's screenshot) is drawn with its own colors, and Capture copies the frame with the UI on it.</summary>
    [Fact]
    public void PanelImageIsDrawnAndCaptured()
    {
        using var gpu = GpuDevice.Create(null);
        using var target = new OffscreenTarget(gpu, Size, Size);
        using var readback = new Readback(gpu, Size, Size);
        var context = ImGuiSetup.CreateContext(UiTheme.Default, 1f, TextWriter.Null, out _);
        try
        {
            using var renderer = new ImGuiRenderer(gpu, target.Format);
            // 2 x 2 image: left column red, right column green.
            var image = renderer.CreateImage(2, 2, [255, 0, 0, 255, 0, 255, 0, 255, 255, 0, 0, 255, 0, 255, 0, 255]);
            var io = ImGui.GetIO();
            io.DisplaySize = new Vector2(Size, Size);
            io.DeltaTime = 1f / 60f;
            for (var frame = 0; frame < 2; frame++)
            {
                ImGui.NewFrame();
                ImGui.GetForegroundDrawList().AddImage(image.Texture, new Vector2(16, 16), new Vector2(112, 112));
                ImGui.Render();
            }
            renderer.Submit(ImGui.GetDrawData());
            renderer.Capture = readback;
            Assert.True(target.Acquire());
            var encoder = WGPU.DeviceCreateCommandEncoder(gpu.Device, null);
            renderer.Encode(encoder, target);
            var commands = WGPU.CommandEncoderFinish(encoder, null);
            WGPU.CommandEncoderRelease(encoder);
            WGPU.QueueSubmit(gpu.Queue, 1, &commands);
            WGPU.CommandBufferRelease(commands);
            target.EndFrame();
            readback.Read(target.IsBgra);
            Assert.Equal(0, gpu.ErrorCount);

            var textures = renderer.TextureCount;
            renderer.DestroyImage(image);
            Assert.Equal(textures - 1, renderer.TextureCount);
            renderer.DestroyContextTextures();
        }
        finally
        {
            ImGui.DestroyContext(context);
        }

        var pixels = readback.Pixels;
        var left = (64 * Size + 32) * 4;
        var right = (64 * Size + 96) * 4;
        Assert.True(pixels[left] > 200 && pixels[left + 1] < 50, $"left of the image is ({pixels[left]}, {pixels[left + 1]}, {pixels[left + 2]}), expected red");
        Assert.True(pixels[right] < 50 && pixels[right + 1] > 200, $"right of the image is ({pixels[right]}, {pixels[right + 1]}, {pixels[right + 2]}), expected green");
        Assert.Equal(0, pixels[3]);
    }
}
