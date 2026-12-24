using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core.Scenes;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

// The audio part of the editor (docs/引擎内表现设计.md 24): zones as boxes in their own color, dashed until selected.

internal sealed class ReverbGizmo : IGizmo<ReverbZoneComponent>
{
    public void Draw(GizmoContext gizmo, in ReverbZoneComponent zone) => ZoneBox.Draw(gizmo, "reverb_zone", UiIcon.Reverb, zone.Size, zone.Fade, gizmo.Theme.DataReverb);
}

internal sealed class EchoGizmo : IGizmo<EchoZoneComponent>
{
    public void Draw(GizmoContext gizmo, in EchoZoneComponent zone) => ZoneBox.Draw(gizmo, "echo_zone", UiIcon.Echo, zone.Size, zone.Fade, gizmo.Theme.DataEcho);
}

internal static class ZoneBox
{
    public static void Draw(GizmoContext gizmo, string component, UiIcon icon, Vector3 size, float fade, Vector4 color)
    {
        gizmo.Icon(icon, color);
        gizmo.Box(size, color);
        if (!gizmo.Selected)
            return;
        // How far it reaches.
        gizmo.Box(size + new Vector3(2f * fade), color with { W = color.W * 0.5f }, dashed: true);
        gizmo.SizeHandles(component, "size", size, color);
    }
}

internal sealed class SoundGizmo : IGizmo<SoundSourceComponent>
{
    public void Draw(GizmoContext gizmo, in SoundSourceComponent source) => gizmo.Icon(UiIcon.Sound, gizmo.Theme.TextPrimary);
}

/// <summary>The four numbers are only offered for <c>custom</c>; next to a preset they would do nothing.</summary>
[Inspector(typeof(ReverbZoneComponent))]
internal sealed class ReverbInspector : IInspector
{
    private ReverbSettings _shown;
    private string _text = "";

    public void Draw(InspectorContext inspector)
    {
        inspector.Field("size");
        inspector.Field("fade");
        inspector.Field("priority");
        inspector.Field("preset");
        var zone = inspector.Get<ReverbZoneComponent>();
        if (zone.Preset == ReverbPreset.Custom)
        {
            inspector.Field("wet");
            inspector.Field("decay");
            inspector.Field("damping");
            inspector.Field("pre_delay");
            return;
        }
        var settings = zone.Settings;
        if (_shown != settings || _text.Length == 0)
        {
            _shown = settings;
            _text = settings.Wet <= 0f ? "没有混响" : FormattableString.Invariant($"混合 {settings.Wet * 100f:0}%，尾音 {settings.Decay:0.0} 秒，高频衰减 {settings.Damping:0.00}，预延迟 {settings.PreDelay * 1000f:0} 毫秒");
        }
        inspector.Ui.Wrapped(_text, UiTone.Muted);
    }
}

/// <summary>Automatic: what was measured, as text. By hand: the three numbers.</summary>
[Inspector(typeof(EchoZoneComponent))]
internal sealed class EchoInspector : IInspector
{
    private EchoEstimate? _shown;
    private string _text = "正在按周围的几何估算…";

    public void Draw(InspectorContext inspector)
    {
        inspector.Field("size");
        inspector.Field("fade");
        inspector.Field("priority");
        inspector.Field("auto");
        if (!inspector.Get<EchoZoneComponent>().Automatic)
        {
            inspector.Field("mix");
            inspector.Field("delay");
            inspector.Field("decay");
            return;
        }
        var estimate = inspector.Editor.Host.Audio?.EstimateOf(inspector.Entity.Name);
        if (estimate != _shown)
        {
            _shown = estimate;
            _text = Describe(estimate);
        }
        inspector.Ui.Wrapped(_text, UiTone.Muted);
        inspector.Ui.Anchor("echo.estimate");
    }

    private static string Describe(EchoEstimate? estimate)
    {
        if (estimate is not { } found)
            return "正在按周围的几何估算…";
        if (found.Enclosure <= 0f)
            return "周围没有东西，没有回声";
        var space = FormattableString.Invariant($"远墙约 {found.FarDistance:0.0} 米，封闭 {found.Enclosure * 100f:0}%");
        if (found.Echo.Mix <= 0f)
            return $"{space}\n空间太小，回声和原声分不开，不加回声";
        return FormattableString.Invariant($"{space}\n每 {found.Echo.Delay:0.00} 秒一次，音量 {found.Echo.Mix * 100f:0}%，每次剩 {found.Echo.Decay * 100f:0}%");
    }
}

internal sealed class SoundImporter : IAssetImporter
{
    public string Extensions => ".sound";

    public string Group => BuiltinItems.Audio;

    public UiIcon Icon => UiIcon.Sound;

    public float Clearance => 1f;

    public string Place(SceneEdit edit, AssetFile file, Matrix4x4 world)
    {
        var id = edit.Add(SceneEdit.ToName(file.Name), null, world);
        edit.Set(id, "sound_source", "sound", file.Path, human: false);
        return id;
    }
}
