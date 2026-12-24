using System.Numerics;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>
/// 潮湿 in the region panel (docs/引擎内表现设计.md 14): how damp the chosen region is by itself
/// (<see cref="RegionMoistureComponent"/>), or in grey what the world gives it.
/// </summary>
internal sealed class RegionMoistureGroup(EditorContext editor)
{
    private const string Component = "region_moisture";

    private static readonly UiRange _share = new(0f, 1f);
    private static readonly UiRange _meters = UiRange.Free(1, 0.05f, "m");
    private static readonly UiRange _factor = UiRange.Free();

    /// <param name="world">What the world's .params say; null = they have no moisture field.</param>
    public void Draw(Ui ui, Region region, MoistureSettings? world)
    {
        var entity = editor.Document.Composed.Find(region.Id);
        var isOwn = entity != null && entity.Has<RegionMoistureComponent>();
        if (world == null && !isOwn)
            return;
        ui.Space(UiSpace.Xs);
        ui.Heading("潮湿");
        if (world == null)
        {
            ui.Wrapped("世界的 .params 里没有 moisture.base，这里的数值还不起作用", UiTone.Warning);
            world = new MoistureSettings(0f, new Vector4(0f, 1f, 1f, 1f), 0.5f);
        }
        using var properties = ui.Properties(marks: false);
        if (ui.Toggle(new UiField("单独设置") { Tooltip = "关掉时用整个世界的默认值" }, ref isOwn).Changed)
        {
            SetOwn(region, isOwn, world);
            return;
        }
        ui.Anchor("regions.moisture");
        var value = isOwn ? entity!.Get<RegionMoistureComponent>() : new RegionMoistureComponent { Base = world.Base, Height = world.Height };
        using var disabled = ui.Disabled(!isOwn);
        if (ui.Number(new UiField("底数") { Tooltip = "没有潮湿源的地方有多潮，0 干 1 湿；试玩时看得到" }, ref value.Base, null, _share).Changed)
            Set(region, "base", FieldText.Format(MathF.Round(value.Base, 2)));
        ui.Anchor("regions.moisture_base");
        var range = new Vector2(value.Height.X, value.Height.Y);
        if (ui.Vector(new UiField("低处 高处") { Tooltip = "潮湿随高度变化的起点和终点，世界坐标" }, ref range, null, _meters).Changed)
            SetHeight(region, range, new Vector2(value.Height.Z, value.Height.W));
        var factor = new Vector2(value.Height.Z, value.Height.W);
        if (ui.Vector(new UiField("倍数") { Tooltip = "底数和潮湿源在低处、高处各乘多少" }, ref factor, null, _factor).Changed)
            SetHeight(region, range, Vector2.Max(factor, Vector2.Zero));
    }

    // Methods of their own: a lambda in a method that runs every frame would allocate its captures every frame.
    private void SetOwn(Region region, bool isOwn, MoistureSettings world) => editor.Edit($"{region.Name} 单独设置潮湿", edit =>
    {
        if (!isOwn)
        {
            edit.RemoveComponent(region.Id, Component);
            return;
        }
        // Starts as it was.
        edit.Set(region.Id, Component, "base", FieldText.Format(world.Base));
        edit.Set(region.Id, Component, "height", FieldText.Format(world.Height));
    });

    private void SetHeight(Region region, Vector2 range, Vector2 factor) => Set(region, "height", FieldText.Format(new Vector4(range.X, MathF.Max(range.Y, range.X + 0.1f), factor.X, factor.Y)));

    private void Set(Region region, string field, string text) => editor.Preview($"region_moisture.{field}", $"改潮湿 {region.Name}", edit => edit.Set(region.Id, Component, field, text));
}
