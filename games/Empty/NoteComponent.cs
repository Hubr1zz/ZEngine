using System.Numerics;
using ZEngine.Core.Scenes;

namespace ZEngine.Games.Empty;

/// <summary>A reminder pinned to a place in the scene while it is being built. The game ignores it.</summary>
[Component("note", Hint = "便签：搭场景时钉在某处的提醒，游戏里不起作用")]
public struct NoteComponent
{
    [Field("text", Hint = "要做什么")] public string Text = "";
    [Field("area", Unit = "m", Min = 0.1, Max = 100, Hint = "提醒说的是多大一块地方")] public Vector3 Area = Vector3.One;
    [Field("done", Hint = "已经做完")] public bool Done;

    public NoteComponent()
    {
    }
}
