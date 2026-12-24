using System.Numerics;
using ZEngine.Core;

namespace ZEngine.Render;

/// <summary>One shadow-map layer to render: which texture, which layer, its view-projection matrix.</summary>
public readonly record struct ShadowView(bool IsCascade, int Layer, Matrix4x4 ViewProj);

/// <summary>Camera parameters the cascades are fitted to.</summary>
public readonly record struct ShadowCamera(CameraPose Pose, float FovDegrees, float Aspect, float Near);

/// <summary>Per-frame shadow and cookie data computed on the CPU (see <see cref="ShadowSetup.Compute"/>).</summary>
public sealed class ShadowFrame
{
    public ShadowUniforms Uniforms;

    /// <summary>Lights with shadow and cookie fields filled, <see cref="Scene.MaxLights"/> entries.</summary>
    public GpuLight[] Lights { get; } = new GpuLight[Scene.MaxLights];

    public uint LightCount { get; set; }

    /// <summary>View-projection of every allocated shadow.local layer.</summary>
    public Matrix4x4[] LocalViewProj { get; } = new Matrix4x4[ShadowSetup.MaxLocalLayers];

    public int CascadeCount { get; set; }

    public int LocalLayerCount { get; set; }

    /// <summary>Lights (by index) that did not fit the local layer budget this frame.</summary>
    public int LocalLightsDropped { get; set; }

    /// <summary>Layers to render this frame: cascades first, then local layers.</summary>
    public List<ShadowView> Views { get; } = [];

    /// <summary>Scratch list of local shadow candidates (light index, score), reused so a frame allocates nothing.</summary>
    internal List<(int Index, float Score)> LocalCandidates { get; } = [];
}

/// <summary>
/// Shadow CPU side. Main light (strongest directional): practical-split cascades, each fitted with the bounding sphere of
/// its view-frustum slice (size independent of camera rotation), orthographic, snapped to whole texels, near plane pushed
/// back to include the whole scene toward the light. Local lights: budget by intensity / camera distance², spot = 1
/// perspective layer (FOV = 2 × outer angle), point = 6 cube faces (90°).
/// </summary>
public static class ShadowSetup
{
    /// <summary>WebGPU default maxTextureArrayLayers.</summary>
    public const int MaxLocalLayers = 256;
    public const float LocalNear = 0.05f;

    /// <summary>Point light cube face directions, in shadow layer order; the shader picks the face by major axis.</summary>
    private static readonly Vector3[] FaceDirections = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
    private static readonly Vector3[] FaceUps = [Vector3.UnitY, Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ, Vector3.UnitY, Vector3.UnitY];

    public static void Compute(ShadowFrame frame, IReadOnlyList<Light> lights, (Vector3 Min, Vector3 Max) bounds, RenderSettings settings, ShadowCamera camera)
    {
        frame.Views.Clear();
        var count = Math.Min(lights.Count, Scene.MaxLights);
        frame.LightCount = (uint)count;
        for (var i = 0; i < count; i++)
            frame.Lights[i] = ToGpu(lights[i], settings);

        var mainLight = FindMainLight(lights, count);
        frame.Uniforms = new ShadowUniforms
        {
            CameraForward = MathUtil.ForwardFromYawPitch(camera.Pose.Yaw, camera.Pose.Pitch),
            MainLight = ShadowUniforms.NoLight,
            DebugView = (uint)settings.DebugView,
            PcfRadius = settings.ShadowPcfRadius,
            TerminatorWidth = settings.ShadowTerminatorWidth,
            CascadeSize = settings.ShadowSize,
            LocalSize = settings.ShadowLocalSize,
            MaxDistance = settings.ShadowMaxDistance,
            CascadeFar = new Vector4(float.MaxValue),
            LightRotation = Matrix4x4.Identity,
            SunTan = RampMath.PenumbraTan(settings.SunAngleDegrees, settings.ShadowEdgeSoftness),
            Pcss = settings.ShadowPcss ? 1u : 0u,
            PcssMaxPx = settings.ShadowPcssMaxPx,
            CookieSourceY = CookieSourceY(settings, bounds),
        };
        frame.CascadeCount = 0;
        var referenceTexel = 2f * MathF.Tan(MathF.PI / 4f) / settings.ShadowLocalSize;
        if (mainLight >= 0)
        {
            ComputeCascades(frame, lights[mainLight], bounds, settings, camera);
            frame.Uniforms.MainLight = (uint)mainLight;
            frame.Lights[mainLight].Shadowed = 1;
            frame.Lights[mainLight].CookieLayer = settings.MainCookie ? (uint)Cookies.LouverLayer : Cookies.WhiteLayer;
            frame.Lights[mainLight].CookieScale = 1f / settings.CookieWorldSize;
            referenceTexel = frame.Uniforms.CascadeTexel.X;
        }
        // shadow.normal_offset is meters at cascade 0 texel size; elsewhere it scales with the texel size.
        frame.Uniforms.OffsetPerTexel = settings.ShadowNormalOffset / referenceTexel;
        AllocateLocal(frame, lights, count, settings, camera.Pose.Position);
    }

    /// <summary>Strongest directional light (first on ties) with positive intensity, or -1.</summary>
    public static int FindMainLight(IReadOnlyList<Light> lights, int count)
    {
        var best = -1;
        for (var i = 0; i < count; i++)
        {
            var light = lights[i];
            if (light.Type != LightType.Directional || light.Intensity <= 0f)
                continue;
            if (best < 0 || light.Intensity > lights[best].Intensity)
                best = i;
        }
        return best;
    }

    /// <summary>cookie.source_y, or the top of the scene bounds when it is 0.</summary>
    public static float CookieSourceY(RenderSettings settings, (Vector3 Min, Vector3 Max) bounds)
    {
        if (settings.CookieSourceY != 0f)
            return settings.CookieSourceY;
        return bounds.Max.Y;
    }

    /// <summary>World -> light space rotation of a directional light (view looking along <paramref name="direction"/>).</summary>
    public static Matrix4x4 LightRotation(Vector3 direction)
    {
        direction = Vector3.Normalize(direction);
        var up = Vector3.UnitY;
        if (MathF.Abs(direction.Y) > 0.99f)
            up = Vector3.UnitZ;
        return Matrix4x4.CreateLookAt(Vector3.Zero, direction, up);
    }

    /// <summary>Far distance of each cascade: lerp(uniform, logarithmic, lambda).</summary>
    public static float[] Splits(int cascades, float near, float far, float lambda)
    {
        var splits = new float[cascades];
        Splits(splits, near, far, lambda);
        return splits;
    }

    /// <summary><see cref="Splits(int, float, float, float)"/> into a caller buffer (one entry per cascade); the per-frame path allocates nothing.</summary>
    public static void Splits(Span<float> splits, float near, float far, float lambda)
    {
        for (var i = 0; i < splits.Length; i++)
        {
            var fraction = (i + 1) / (float)splits.Length;
            var logarithmic = near * MathF.Pow(far / near, fraction);
            var uniform = near + (far - near) * fraction;
            splits[i] = lambda * logarithmic + (1f - lambda) * uniform;
        }
    }

    /// <summary>
    /// Smallest sphere containing the frustum slice [<paramref name="near"/>, <paramref name="far"/>]: center distance
    /// along the view axis and radius. <paramref name="k2"/> = tan²(fovY/2) + tan²(fovX/2).
    /// </summary>
    public static (float Center, float Radius) SliceSphere(float near, float far, float k2)
    {
        var center = 0.5f * (near + far) * (1f + k2);
        if (center > far)
            center = far;
        var radius = MathF.Sqrt((far - center) * (far - center) + far * far * k2);
        return (center, radius);
    }

    private static void ComputeCascades(ShadowFrame frame, Light light, (Vector3 Min, Vector3 Max) bounds, RenderSettings settings, ShadowCamera camera)
    {
        var cascades = Math.Clamp(settings.ShadowCascades, 1, ShadowUniforms.MaxCascades);
        var rotation = LightRotation(light.Direction);
        frame.Uniforms.LightRotation = rotation;

        // Scene depth range along the light (view space looks down -Z, so depth = -z).
        var sceneNear = float.MaxValue;
        for (var corner = 0; corner < 8; corner++)
        {
            var point = new Vector3((corner & 1) == 0 ? bounds.Min.X : bounds.Max.X, (corner & 2) == 0 ? bounds.Min.Y : bounds.Max.Y, (corner & 4) == 0 ? bounds.Min.Z : bounds.Max.Z);
            sceneNear = MathF.Min(sceneNear, -Vector3.Transform(point, rotation).Z);
        }

        var tanY = MathF.Tan(camera.FovDegrees * MathUtil.DegToRad * 0.5f);
        var tanX = tanY * camera.Aspect;
        var k2 = tanY * tanY + tanX * tanX;
        var forward = MathUtil.ForwardFromYawPitch(camera.Pose.Yaw, camera.Pose.Pitch);
        Span<float> splits = stackalloc float[cascades];
        Splits(splits, camera.Near, settings.ShadowMaxDistance, settings.ShadowSplitLambda);
        Span<float> far = stackalloc float[ShadowUniforms.MaxCascades];
        Span<float> texels = stackalloc float[ShadowUniforms.MaxCascades];
        Span<float> depthRanges = stackalloc float[ShadowUniforms.MaxCascades];
        far.Fill(float.MaxValue);
        var previous = camera.Near;
        for (var i = 0; i < cascades; i++)
        {
            var (centerDistance, radius) = SliceSphere(previous, splits[i], k2);
            previous = splits[i];
            var texel = 2f * radius / settings.ShadowSize;
            var center = Vector3.Transform(camera.Pose.Position + forward * centerDistance, rotation);
            // Snap the light-space center to whole texels so the map only moves in texel steps (no shimmering).
            var x = MathF.Floor(center.X / texel) * texel;
            var y = MathF.Floor(center.Y / texel) * texel;
            var depth = -center.Z;
            var nearPlane = MathF.Min(sceneNear, depth - radius) - 1f;
            var farPlane = depth + radius;
            var projection = Matrix4x4.CreateOrthographicOffCenter(x - radius, x + radius, y - radius, y + radius, nearPlane, farPlane);
            var viewProj = rotation * projection;
            frame.Uniforms.CascadeViewProj[i] = viewProj;
            far[i] = splits[i];
            texels[i] = texel;
            depthRanges[i] = farPlane - nearPlane;
            frame.Views.Add(new ShadowView(true, i, viewProj));
        }
        frame.Uniforms.CascadeFar = new Vector4(far);
        frame.Uniforms.CascadeTexel = new Vector4(texels);
        frame.Uniforms.CascadeDepthRange = new Vector4(depthRanges);
        frame.Uniforms.CascadeCount = (uint)cascades;
        frame.CascadeCount = cascades;
    }

    private static void AllocateLocal(ShadowFrame frame, IReadOnlyList<Light> lights, int count, RenderSettings settings, Vector3 cameraPosition)
    {
        var candidates = frame.LocalCandidates;
        candidates.Clear();
        for (var i = 0; i < count; i++)
        {
            var light = lights[i];
            if (light.Type == LightType.Directional || light.Intensity <= 0f || light.IsGlow)
                continue;
            var distanceSquared = MathF.Max(Vector3.DistanceSquared(cameraPosition, light.Position), 0.01f);
            candidates.Add((i, light.Intensity / distanceSquared));
        }
        candidates.Sort(CompareCandidates);

        var maxLayers = Math.Clamp(settings.ShadowLocalMaxLayers, 1, MaxLocalLayers);
        var layers = 0;
        var dropped = 0;
        foreach (var (index, _) in candidates)
        {
            var light = lights[index];
            var needed = light.Type == LightType.Spot ? 1 : 6;
            if (layers + needed > maxLayers)
            {
                dropped++;
                continue;
            }
            var far = light.Range > 0f ? light.Range : settings.ShadowLocalFar;
            var fov = MathF.PI / 2f;
            if (light.Type == LightType.Spot)
                fov = Math.Clamp(light.OuterConeAngle * 2f, 1f * MathUtil.DegToRad, 170f * MathUtil.DegToRad);
            var projection = Matrix4x4.CreatePerspectiveFieldOfView(fov, 1f, LocalNear, far);
            for (var face = 0; face < needed; face++)
            {
                var direction = FaceDirections[face];
                var up = FaceUps[face];
                if (light.Type == LightType.Spot)
                {
                    direction = Vector3.Normalize(light.Direction);
                    up = MathF.Abs(direction.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
                }
                var viewProj = Matrix4x4.CreateLookAt(light.Position, light.Position + direction, up) * projection;
                frame.LocalViewProj[layers + face] = viewProj;
                frame.Views.Add(new ShadowView(false, layers + face, viewProj));
            }
            ref var gpu = ref frame.Lights[index];
            gpu.Shadowed = 1;
            gpu.ShadowLayer = (uint)layers;
            gpu.ShadowTexelPerMeter = 2f * MathF.Tan(fov * 0.5f) / settings.ShadowLocalSize;
            layers += needed;
        }
        frame.LocalLayerCount = layers;
        frame.LocalLightsDropped = dropped;
    }

    /// <summary>Highest score first; ties keep file order.</summary>
    private static int CompareCandidates((int Index, float Score) a, (int Index, float Score) b)
    {
        var byScore = b.Score.CompareTo(a.Score);
        if (byScore != 0)
            return byScore;
        return a.Index.CompareTo(b.Index);
    }

    /// <summary>Radius of the lit air a glow stands for, as a share of its range: a wall close to its center gets no bright spot.</summary>
    private const float GlowSize = 0.25f;

    private static GpuLight ToGpu(Light light, RenderSettings settings)
    {
        return new GpuLight
        {
            Position = light.Position,
            Kind = (uint)light.Type,
            Direction = Vector3.Normalize(light.Direction),
            Range = light.Range,
            Color = light.Color,
            Intensity = light.Intensity,
            InnerCos = MathF.Cos(light.InnerConeAngle),
            OuterCos = MathF.Cos(light.OuterConeAngle),
            CookieLayer = Cookies.WhiteLayer,
            CookieScale = 1f,
            Tint = light.Tint,
            VolIntensity = light.VolIntensity,
            VolRange = light.VolRange,
            Size = light.IsGlow ? light.Range * GlowSize : 0f,
        };
    }
}
