using System.Numerics;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Tests;

/// <summary>Screen-space contact shadows: the march (CPU mirror <see cref="ContactShadowMath"/>) and the shadow.contact.* parameters.</summary>
public sealed class ContactShadowTests
{
    private const float CameraZ = 10f;
    private const float PixelSize = 0.005f;

    /// <summary>
    /// Orthographic view down −Z onto a wall (z = 0) with a block (x, y in [0, 0.2], z in [0, 0.15]) in front of it, light
    /// toward (−1, 0, 1): a wall pixel 5 cm right of the block is in contact shadow (hit fade (t / length)² well below 1), one 40 cm away is lit (the block is
    /// beyond shadow.contact.length), and a normal facing away from the light is left to N·L (1).
    /// </summary>
    [Fact]
    public void BlockShadowsNearbyWallOnly()
    {
        var toLight = Vector3.Normalize(new Vector3(-1f, 0f, 1f));
        Assert.True(Trace(new Vector3(0.25f, 0.1f, 0f), Vector3.UnitZ, toLight, 0.5f) < 0.3f);
        Assert.Equal(1f, Trace(new Vector3(0.6f, 0.1f, 0f), Vector3.UnitZ, toLight, 0.5f));
        Assert.Equal(1f, Trace(new Vector3(0.25f, 0.1f, 0f), -Vector3.UnitZ, toLight, 0.5f));
        // Every jitter value finds the block: the shadow does not flicker between frames.
        for (var noise = 0f; noise < 1f; noise += 0.125f)
            Assert.True(Trace(new Vector3(0.22f, 0.1f, 0f), Vector3.UnitZ, toLight, noise) < 0.15f);
    }

    /// <summary>An occluder farther in front of the ray than the thickness (a silhouette far ahead) casts nothing; a flat wall does not shadow itself.</summary>
    [Fact]
    public void ThickGapAndFlatWallStayLit()
    {
        Assert.False(ContactShadowMath.Occludes(10f, 9.5f, 0.01f, ContactShadowMath.Thickness(0.2f)));
        Assert.True(ContactShadowMath.Occludes(10f, 9.9f, 0.01f, ContactShadowMath.Thickness(0.2f)));
        Assert.False(ContactShadowMath.Occludes(10f, 9.995f, 0.01f, 0.2f));
        var toLight = Vector3.Normalize(new Vector3(1f, 1f, 1f));
        Assert.Equal(1f, Trace(new Vector3(-1f, -1f, 0f), Vector3.UnitZ, toLight, 0.3f));
        Assert.Equal(0.05f, ContactShadowMath.Thickness(0.01f));
        Assert.Equal(0.3f, ContactShadowMath.Thickness(0.3f));
        Assert.Equal(0f, ContactShadowMath.StepDistance(0, 12, 0f, 0.2f));
        Assert.True(ContactShadowMath.StepDistance(11, 12, 0.999f, 0.2f) < 0.2f);
        Assert.Equal(0.25f, ContactShadowMath.Fade(0.1f, 0.2f), 5);
        Assert.Equal(1f, ContactShadowMath.Fade(0.3f, 0.2f));
    }

    [Fact]
    public void ParametersParseAndClamp()
    {
        var settings = new RenderSettings();
        Assert.False(settings.ContactShadowEnabled);
        Assert.Equal(0.2f, settings.ContactShadowLength);
        Assert.Equal(12, settings.ContactShadowSteps);
        var log = new StringWriter();
        settings.Apply(Params("shadow.contact.enabled = 1\nshadow.contact.length = 5\nshadow.contact.steps = 100\ndebug.view = contact_shadow\n"), log);
        Assert.True(settings.ContactShadowEnabled);
        Assert.Equal(RenderSettings.ContactShadowLengthMax, settings.ContactShadowLength);
        Assert.Equal(RenderSettings.ContactShadowStepsMax, settings.ContactShadowSteps);
        Assert.Equal(DebugView.ContactShadow, settings.DebugView);
        Assert.True(settings.TaaAllowedInView);
        settings.Apply(Params("shadow.contact.enabled = 0\nshadow.contact.length = 0\nshadow.contact.steps = 1\n"), log);
        Assert.False(settings.ContactShadowEnabled);
        Assert.Equal(RenderSettings.ContactShadowLengthMin, settings.ContactShadowLength);
        Assert.Equal(RenderSettings.ContactShadowStepsMin, settings.ContactShadowSteps);
        // Not a number keeps the value.
        settings.Apply(Params("shadow.contact.length = nan\n"), log);
        Assert.Equal(RenderSettings.ContactShadowLengthMin, settings.ContactShadowLength);
    }

    private static ParamFile Params(string text)
    {
        Assert.True(ParamFile.TryParse(text, out var file, out var error), error);
        return file;
    }

    private static float Trace(Vector3 position, Vector3 normal, Vector3 toLight, float noise)
    {
        var start = Texel(position);
        return ContactShadowMath.Trace(position, normal, toLight, CameraZ - position.Z, PixelSize / CameraZ, 0.2f, 12, noise, q =>
        {
            var texel = Texel(q);
            var center = new Vector2((texel.X + 0.5f) * PixelSize, (texel.Y + 0.5f) * PixelSize);
            return (true, texel == start, CameraZ - q.Z, CameraZ - SceneZ(center));
        });
    }

    private static (int X, int Y) Texel(Vector3 p) => ((int)MathF.Floor(p.X / PixelSize), (int)MathF.Floor(p.Y / PixelSize));

    // Front-most surface along −Z at (x, y): the block's front face, else the wall.
    private static float SceneZ(Vector2 p) => p.X is >= 0f and <= 0.2f && p.Y is >= 0f and <= 0.2f ? 0.15f : 0f;
}

/// <summary>Contact shadows through the real pipeline (needs a GPU adapter).</summary>
[Collection(GpuCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class ContactShadowGpuTests
{
    private const int Size = 512;

    /// <summary>
    /// A box on the ground lit from the upper left (light travelling +X), seen from the +X side (debug.view =
    /// contact_shadow): the ground touching the box's shadow side is in contact shadow, open ground is not, and with
    /// shadow.contact.enabled = 0 the view is white.
    /// </summary>
    [Fact]
    public void GroundNextToBoxDarkensOnShadowSide()
    {
        var scene = BoxScene();
        var settings = new RenderSettings { DebugView = DebugView.ContactShadow, BloomEnabled = false, ContactShadowEnabled = true };
        var result = Headless.Render(scene, Size, Size, settings);
        Assert.Equal(0, result.GpuErrors);
        var viewProj = FlyCamera.View(scene.DefaultCamera()) * Matrix4x4.CreatePerspectiveFieldOfView(settings.FovDegrees * MathUtil.DegToRad, 1f, Renderer.NearPlane, 1000f);
        var contact = Mean(result, viewProj, z => new Vector3(0.53f, 0f, z));
        var open = Mean(result, viewProj, z => new Vector3(1.5f, 0f, z));
        Assert.True(open > 250, $"open ground contact visibility {open} (expected white)");
        Assert.True(contact < 100, $"ground at the box foot {contact} (expected contact shadow)");

        // Small AO off: the Ssao pass still carries the contact shadow into ao.small.
        settings.AoStrength = 0f;
        var withoutAo = Headless.Render(scene, Size, Size, settings);
        Assert.Equal(0, withoutAo.GpuErrors);
        Assert.Equal(result.Pixels, withoutAo.Pixels);

        settings.ContactShadowEnabled = false;
        var off = Headless.Render(scene, Size, Size, settings);
        Assert.True(Mean(off, viewProj, z => new Vector3(0.53f, 0f, z)) > 250);
    }

    /// <summary>
    /// The lit image: with shadow.contact.enabled = 1 the lighting pipeline (16 sampled textures, the wgpu default limit) is
    /// created and runs without GPU errors (the box foot already lies in the cascaded shadow, so the picture itself is not
    /// compared); the small AO view (ao.small R) is the same bytes with contact shadows on and off; and while off,
    /// shadow.contact.length / steps change nothing.
    /// </summary>
    [Fact]
    public void EnabledRendersWithoutErrorsAndOffIsInert()
    {
        var scene = BoxScene();
        var settings = new RenderSettings { BloomEnabled = false, TaaEnabled = false };
        var off = Headless.Render(scene, Size, Size, settings);
        Assert.Equal(0, off.GpuErrors);
        settings.ContactShadowLength = 0.5f;
        settings.ContactShadowSteps = 24;
        var offOtherValues = Headless.Render(scene, Size, Size, settings);
        Assert.Equal(off.Pixels, offOtherValues.Pixels);

        settings.ContactShadowLength = 0.2f;
        settings.ContactShadowSteps = 12;
        settings.ContactShadowEnabled = true;
        var on = Headless.Render(scene, Size, Size, settings);
        Assert.Equal(0, on.GpuErrors);

        settings.DebugView = DebugView.AoSmall;
        var aoOn = Headless.Render(scene, Size, Size, settings);
        settings.ContactShadowEnabled = false;
        var aoOff = Headless.Render(scene, Size, Size, settings);
        Assert.Equal(aoOff.Pixels, aoOn.Pixels);
    }

    private static Scene BoxScene()
    {
        var scene = new Scene("contact");
        var material = scene.DefaultMaterialIndex();
        scene.Meshes.Add(BuiltinScenes.Box("ground", new Vector3(-10f, -0.1f, -10f), new Vector3(10f, 0f, 10f)));
        scene.Meshes.Add(BuiltinScenes.Box("box", new Vector3(-0.5f, 0f, -0.5f), new Vector3(0.5f, 1f, 0.5f)));
        scene.Instances.Add(new MeshInstance(0, Matrix4x4.Identity, new Vector4(0.8f, 0.8f, 0.8f, 1f), material));
        scene.Instances.Add(new MeshInstance(1, Matrix4x4.Identity, new Vector4(0.8f, 0.8f, 0.8f, 1f), material));
        scene.Lights.Add(new Light(LightType.Directional, Vector3.Zero, Vector3.Normalize(new Vector3(1f, -1f, 0f)), Vector3.One, 3f, 0f, 0f, 0f));
        var position = new Vector3(3f, 1.5f, 0.5f);
        var (yaw, pitch) = MathUtil.YawPitchFromForward(new Vector3(0.5f, 0f, 0f) - position);
        scene.Camera = new CameraPose(position, yaw, pitch);
        return scene;
    }

    // Mean grey along z = -0.3..0.3.
    private static float Mean(HeadlessResult result, Matrix4x4 viewProj, Func<float, Vector3> point)
    {
        var sum = 0f;
        const int count = 25;
        for (var i = 0; i < count; i++)
        {
            var clip = Vector4.Transform(new Vector4(point(-0.3f + 0.6f * i / (count - 1)), 1f), viewProj);
            var x = (int)((clip.X / clip.W * 0.5f + 0.5f) * Size);
            var y = (int)((0.5f - clip.Y / clip.W * 0.5f) * Size);
            sum += result.Pixels[(y * result.Width + x) * 4];
        }
        return sum / count;
    }
}
