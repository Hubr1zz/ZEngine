using System.Globalization;
using ZEngine.Core.Scenes;

/// <summary>One heading and field table per component of the engine.</summary>
static class ComponentSection
{
    public static void Write(List<string> lines, IReadOnlyCollection<ComponentType> components)
    {
        lines.Add("");
        lines.Add("## 场景组件");
        lines.Add("");
        lines.Add("写法是 `entity.<实体>.<组件>.<字段> = <值>`，格式见 `docs/场景格式.md`。范围一栏空着表示不限。");
        foreach (var component in components)
        {
            lines.Add("");
            lines.Add($"### {component.Id}");
            lines.Add("");
            lines.Add($"{Cell(component.Hint)}（`{component.DataType.Namespace}.{component.DataType.Name}`）");
            if (component.Fields.Count == 0)
                continue;
            lines.Add("");
            lines.Add("| 字段 | 类型 | 默认值 | 单位 | 范围或可选值 | 说明 |");
            lines.Add("|---|---|---|---|---|---|");
            foreach (var field in component.Fields)
                lines.Add($"| `{field.Name}` | {field.Kind} | {Default(field)} | {Cell(field.Unit)} | {Allowed(field)} | {Cell(field.Hint)} |");
        }
    }

    private static string Default(ComponentField field) => field.DefaultText.Length == 0 ? "（空）" : $"`{Cell(field.DefaultText)}`";

    private static string Allowed(ComponentField field)
    {
        if (field.Options.Count > 0)
            return string.Join(" / ", field.Options.Select(option => $"`{option}`"));
        if (field.AssetExtensions.Length > 0)
            return $"`{field.AssetExtensions}`";
        var hasMin = double.IsFinite(field.Min);
        var hasMax = double.IsFinite(field.Max);
        if (hasMin && hasMax)
            return $"{Number(field.Min)} 到 {Number(field.Max)}";
        if (hasMin)
            return $"≥ {Number(field.Min)}";
        return hasMax ? $"≤ {Number(field.Max)}" : "";
    }

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string Cell(string text) => Whitespace.Collapse(text).Replace("|", "\\|");
}
