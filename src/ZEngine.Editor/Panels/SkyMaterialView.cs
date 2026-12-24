using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Tools;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>
/// The 材质 group of an object with a sky material (docs/引擎内表现设计.md 11): that the weather drives it, and what the
/// atmosphere profiles add up to for it now. Read only: the values are edited in the 大气 panel.
/// </summary>
internal sealed class SkyMaterialView(EditorApp app, EditorContext editor)
{
    private (Scene? Scene, ComposedEntity? Entity) _cached;
    private string? _material;

    public void Draw(Ui ui, ComposedEntity entity)
    {
        if (_cached != (editor.Drawn, entity))
        {
            _cached = (editor.Drawn, entity);
            _material = SkyMaterialOf(editor.Drawn, entity.Id);
        }
        ref readonly var atmosphere = ref app.View.Renderer.Atmosphere;
        if (_material == null || atmosphere.ShareCount == 0)
            return;
        ui.Space(UiSpace.Xs);
        var open = ui.Group("材质", _material, defaultOpen: true);
        ui.Anchor("inspector.sky");
        if (!open)
            return;
        ui.Icon(UiIcon.Weather, UiTone.Accent);
        ui.SameRow(UiSpace.Xs);
        ui.Text("受天气控制", UiTone.Accent);
        if (ui.Hovered)
            ui.Tooltip($"{AtmosphereNames.Describe(atmosphere.Weights)}\n在“大气”面板里改每份档案");
        ui.Anchor("inspector.sky.weather");
        using var rows = ui.Properties(marks: false);
        if (!rows.Visible)
            return;
        ui.Readout(new UiField("颜色") { Tooltip = "sky.row：取自调色板的哪一行" }, Rows(atmosphere));
        ui.Readout(new UiField("亮度") { Tooltip = "sky.intensity" }, $"{atmosphere[AtmosphereField.SkyIntensity]:0.###}");
        ui.Readout(new UiField("受雾") { Tooltip = "sky.fog" }, $"{atmosphere[AtmosphereField.SkyFog]:0.##}");
        ui.Readout(new UiField("板后加雾") { Tooltip = "sky.fog_bias" }, $"{atmosphere[AtmosphereField.SkyFogBias]:0.##}");
    }

    private static UiText Rows(in Atmosphere atmosphere)
    {
        var text = new UiText(0, 0);
        for (var i = 0; i < atmosphere.ShareCount; i++)
        {
            var share = atmosphere.Shares[i];
            if (i > 0)
                text.AppendLiteral(" + ");
            var row = share.SkyRow ?? MaterialEntry.NoRow;
            text.AppendLiteral(row == MaterialEntry.NoRow ? "材质的颜色" : row);
            if (atmosphere.ShareCount == 1)
                break;
            text.AppendLiteral(" ");
            text.AppendFormatted(share.Weight * 100f, "0");
            text.AppendLiteral("%");
        }
        return text;
    }

    private static string? SkyMaterialOf(Scene scene, string entity)
    {
        for (var i = 0; i < scene.PlacedInstances; i++)
        {
            if (scene.InstanceOwners[i] != entity)
                continue;
            var material = scene.Materials[scene.Instances[i].MaterialIndex];
            if (material is { Emissive: true, EmissiveKind: EmissiveKind.Sky })
                return material.Name;
        }
        return null;
    }
}
