using ZEngine.Core.Scenes;

namespace ZEngine.Animation;

/// <summary>Animation budget of a scene; at most one, none means no limit. See <see cref="AnimationBudgetParams"/>.</summary>
[Component("animation_budget", Hint = "动画每 tick 的预算和显示距离")]
public record struct AnimationBudgetComponent()
{
    [Field("budget_us", Unit = "us", Min = 0, Hint = "每 tick 的骨架求值预算")]
    public float BudgetUs = 400f;

    [Field("full_distance", Unit = "m", Min = 0, Hint = "离焦点生物多近时画全部细节")]
    public float FullDistance = 3f;

    [Field("visible_distance", Unit = "m", Min = 0, Hint = "超过这个距离不画")]
    public float VisibleDistance = 9f;
}
