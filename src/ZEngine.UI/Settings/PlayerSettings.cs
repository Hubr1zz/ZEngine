using ZEngine.Core;

namespace ZEngine.UI;

/// <summary>
/// The settings every ZEngine game has (<c>引擎内表现设计.md</c> 第 27 条): bus volumes, mouse and stick, window, UI size.
/// They multiply or replace what the repository's texts say and never change those texts.
/// </summary>
public static class PlayerSettings
{
    [Id("setting.audio.master")] public const string MasterVolume = "setting.audio.master";
    [Id("setting.audio.music")] public const string MusicVolume = "setting.audio.music";
    [Id("setting.audio.ambient")] public const string AmbientVolume = "setting.audio.ambient";
    [Id("setting.audio.effects")] public const string EffectsVolume = "setting.audio.effects";
    [Id("setting.audio.interface")] public const string InterfaceVolume = "setting.audio.interface";
    [Id("setting.mouse.sensitivity")] public const string MouseSensitivity = "setting.mouse.sensitivity";
    [Id("setting.mouse.invert_y")] public const string MouseInvertY = "setting.mouse.invert_y";
    [Id("setting.stick.sensitivity")] public const string StickSensitivity = "setting.stick.sensitivity";
    [Id("setting.stick.invert_y")] public const string StickInvertY = "setting.stick.invert_y";
    [Id("setting.window.mode")] public const string WindowMode = "setting.window.mode";
    [Id("setting.ui.scale")] public const string UiScale = "setting.ui.scale";

    /// <summary>Word of <see cref="WindowMode"/> for the whole screen.</summary>
    public const string Fullscreen = "fullscreen";

    public static UiSettings Create() => new(
    [
        Volume(MasterVolume, "总音量"),
        Volume(MusicVolume, "音乐音量"),
        Volume(AmbientVolume, "环境音量"),
        Volume(EffectsVolume, "效果音量"),
        Volume(InterfaceVolume, "界面音量"),
        Sensitivity(MouseSensitivity, "鼠标灵敏度"),
        new UiSetting(MouseInvertY, "鼠标上下反转", UiSettingKind.Flag, 0f),
        Sensitivity(StickSensitivity, "摇杆灵敏度"),
        new UiSetting(StickInvertY, "摇杆上下反转", UiSettingKind.Flag, 0f),
        new UiSetting(WindowMode, "显示方式", UiSettingKind.Choice, 0f) { Choices = [("window", "窗口"), (Fullscreen, "全屏")] },
        new UiSetting(UiScale, "界面大小", UiSettingKind.Choice, 1f) { Choices = [("0.75", "75%"), ("1", "100%"), ("1.25", "125%"), ("1.5", "150%"), ("1.75", "175%"), ("2", "200%")] },
    ]);

    private static UiSetting Volume(string id, string label) => new(id, label, UiSettingKind.Number, 1f, 0f, 1f, 0.05f, "%");

    private static UiSetting Sensitivity(string id, string label) => new(id, label, UiSettingKind.Number, 1f, 0.1f, 3f, 0.1f, "×");
}
