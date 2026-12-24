using ZEngine.Core.Scenes;
using ZEngine.Tools.Kit;

namespace ZEngine.Editor;

/// <summary>Which icon and title a component has in lists.</summary>
internal static class EditorIcons
{
    public static UiIcon Of(ComposedEntity entity)
    {
        if (entity.Source.Source.Prefab != null && entity.Source.Child.Length == 0)
            return UiIcon.Prefab;
        // The first component that says what the entity is.
        foreach (var (path, _) in entity.Source.Values)
        {
            if (Of(path.Component) is var icon && icon != UiIcon.None)
                return icon;
        }
        return entity.Children.Count > 0 ? UiIcon.Folder : UiIcon.Empty;
    }

    public static UiIcon Of(string component) => component switch
    {
        "light" => UiIcon.Light,
        "camera" => UiIcon.Camera,
        "model" => UiIcon.Model,
        "box" => UiIcon.Cube,
        "emitter" => UiIcon.Particles,
        "wind_volume" => UiIcon.Wind,
        "water" or "moisture_source" or "puddle_mask" => UiIcon.Water,
        "grass" or "grass_sheet" or "heightfield" or "dressing" => UiIcon.Grass,
        "reverb_zone" => UiIcon.Reverb,
        "echo_zone" => UiIcon.Echo,
        "sound_source" => UiIcon.Sound,
        "region" => UiIcon.Region,
        "creature" => UiIcon.Creature,
        _ => UiIcon.None,
    };

    /// <summary>The short Chinese name: the hint up to its first punctuation.</summary>
    public static string Title(ComponentType type)
    {
        if (type.Id == SceneNames.TransformId)
            return "变换";
        var end = type.Hint.AsSpan().IndexOfAny("：，；（");
        return type.Hint.Length == 0 ? type.Id : type.Hint[..(end < 0 ? type.Hint.Length : end)];
    }
}
