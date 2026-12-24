using System.Globalization;
using ZEngine.Core;

namespace ZEngine.UI;

public enum UiSettingKind
{
    /// <summary>A number in a range, shown as a slider.</summary>
    Number,

    /// <summary>On or off.</summary>
    Flag,

    /// <summary>One of several words.</summary>
    Choice,
}

/// <summary>One thing the player can set. Its text form (<see cref="UiSettings.ToText"/>) is the number, <c>true</c>/<c>false</c> or the choice's word.</summary>
/// <param name="Label">What the editor calls it.</param>
/// <param name="Default">The number, 0 or 1, or the index of the choice.</param>
/// <param name="Suffix">Shown behind a number: <c>%</c> shows hundredths, anything else follows the number.</param>
public sealed record UiSetting(string Id, string Label, UiSettingKind Kind, float Default, float Min = 0f, float Max = 1f, float Step = 1f, string Suffix = "")
{
    /// <summary>For <see cref="UiSettingKind.Choice"/>: the word in the file and what the player reads.</summary>
    public IReadOnlyList<(string Word, string Label)> Choices { get; init; } = [];

    /// <summary>The nearest value the setting can have.</summary>
    internal float Snap(float value)
    {
        if (Kind == UiSettingKind.Flag)
            return value > 0.5f ? 1f : 0f;
        if (Kind == UiSettingKind.Choice)
            return Math.Clamp(MathF.Round(value), 0f, Choices.Count - 1);
        var steps = MathF.Round((Math.Clamp(value, Min, Max) - Min) / Step);
        return MathF.Min(MathF.Round(Min + steps * Step, 4), Max);
    }

    internal string Write(float value) => Kind switch
    {
        UiSettingKind.Flag => value > 0.5f ? "true" : "false",
        UiSettingKind.Choice => Choices[(int)value].Word,
        _ => value.ToString("0.####", CultureInfo.InvariantCulture),
    };

    internal bool TryRead(string text, out float value, out string expected)
    {
        value = Default;
        switch (Kind)
        {
            case UiSettingKind.Flag:
                expected = "true or false";
                value = text == "true" ? 1f : 0f;
                return text is "true" or "false";
            case UiSettingKind.Choice:
                expected = string.Join(", ", Choices.Select(choice => choice.Word));
                for (var i = 0; i < Choices.Count; i++)
                {
                    value = i;
                    if (Choices[i].Word == text)
                        return true;
                }
                return false;
            default:
                expected = string.Create(CultureInfo.InvariantCulture, $"a number from {Min} to {Max}");
                return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value >= Min && value <= Max;
        }
    }
}

/// <summary>
/// The player's settings while the game runs. Sliders, toggles and dropdowns bound to a setting change it here; the host
/// applies everything again when <see cref="Version"/> moved. <see cref="SettingsFile"/> keeps them on disk.
/// </summary>
public sealed class UiSettings
{
    private readonly UiSetting[] _settings;
    private readonly float[] _values;
    private readonly Dictionary<string, int> _indices = new(StringComparer.Ordinal);

    public UiSettings(IReadOnlyList<UiSetting> settings)
    {
        _settings = [.. settings];
        _values = new float[_settings.Length];
        for (var i = 0; i < _settings.Length; i++)
        {
            _indices.Add(_settings[i].Id, i);
            _values[i] = _settings[i].Default;
        }
    }

    public IReadOnlyList<UiSetting> Definitions => _settings;

    /// <summary>Goes up with every changed value.</summary>
    public int Version { get; private set; }

    public bool Has(string id) => _indices.ContainsKey(id);

    public UiSetting Definition(string id) => _settings[_indices[id]];

    public float Get(string id) => _values[_indices[id]];

    public bool IsOn(string id) => Get(id) > 0.5f;

    /// <summary>The word of the choice in use.</summary>
    public string Word(string id) => Definition(id).Choices[(int)Get(id)].Word;

    /// <summary>Sets a value, snapped to the setting's range and step.</summary>
    public void Set(string id, float value)
    {
        var index = _indices[id];
        value = _settings[index].Snap(value);
        if (_values[index] == value)
            return;
        _values[index] = value;
        Version++;
    }

    /// <summary>The settings file: every setting with its value.</summary>
    public string ToText()
    {
        var lines = new List<string> { "# 玩家设置，由游戏写入。删掉一行就恢复那一项的默认值，删掉文件就全部恢复。", "" };
        for (var i = 0; i < _settings.Length; i++)
            lines.Add($"{_settings[i].Id} = {_settings[i].Write(_values[i])}");
        return string.Join('\n', lines) + "\n";
    }

    /// <summary>Takes the values of a settings text. A line that cannot be read keeps the default and is told as <c>line N: problem</c>; keys of other versions are ignored.</summary>
    public IReadOnlyList<string> Load(string text)
    {
        var problems = new List<string>();
        var number = 0;
        for (var i = 0; i < _settings.Length; i++)
            _values[i] = _settings[i].Default;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            // Line by line: one broken line must not cost the player the others.
            if (!ParamDocument.TryParse(raw, out var document, out var error))
            {
                problems.Add($"line {number}: {error["line 1: ".Length..]}");
                continue;
            }
            foreach (var entry in document.Entries)
            {
                if (!_indices.TryGetValue(entry.Key, out var index))
                    continue;
                if (_settings[index].TryRead(entry.Value, out var value, out var expected))
                    _values[index] = _settings[index].Snap(value);
                else
                    problems.Add($"line {number}: {entry.Key} must be {expected}, got '{entry.Value}'");
            }
        }
        Version++;
        return problems;
    }
}
