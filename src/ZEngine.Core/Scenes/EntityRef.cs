namespace ZEngine.Core.Scenes;

/// <summary>A component field that names another entity (<c>entity.lamp_07</c>, or <c>none</c>). Composing a scene checks that it exists.</summary>
public readonly record struct EntityRef(string Id)
{
    public const string None = "none";

    public bool IsNone => string.IsNullOrEmpty(Id);

    public override string ToString() => IsNone ? None : Id;
}
