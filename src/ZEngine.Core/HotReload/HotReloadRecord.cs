#if DEBUG
namespace ZEngine.Core.HotReload;

/// <summary>Hot reload layer (<c>预研规划.md</c> 第 7 节"S1 补充：热重载分层"); the log writes it as L1, L2, L4.</summary>
public enum HotReloadLayer
{
    /// <summary>Data and resources: params, palettes, WGSL, textures.</summary>
    Data = 1,

    /// <summary>.NET hot reload (dotnet watch, MetadataUpdateHandler).</summary>
    Code = 2,

    /// <summary>Restart plus replay ("重启并回放").</summary>
    Restart = 4,
}

public enum HotReloadOutcome
{
    /// <summary>The change is live.</summary>
    Applied,

    /// <summary>Compile or load error; the previous working version keeps running.</summary>
    Failed,

    /// <summary>The change cannot be applied while running; a restart is needed.</summary>
    NeedsRestart,

    /// <summary>A note (restart requested, resumed at tick N).</summary>
    Info,
}

/// <summary>
/// One hot reload result. <see cref="File"/> is repo-relative where possible (or a type list for layer 2);
/// <see cref="Line"/>/<see cref="Column"/> are 1-based, 0 when unknown. <see cref="Key"/> ties a later success to the
/// open failure or restart reason it resolves (default: <see cref="File"/>).
/// </summary>
public sealed record HotReloadRecord(HotReloadLayer Layer, HotReloadOutcome Outcome, string Kind, string File, string Summary)
{
    public DateTime Time { get; init; } = DateTime.Now;

    /// <summary>How many items this record covers (shaders rebuilt, types updated), for the "已热重载：3 个类型" toast.</summary>
    public int Count { get; init; } = 1;

    public int Line { get; init; }

    public int Column { get; init; }

    /// <summary>Full error text (several lines), shown when a failed row is expanded and indented in the log.</summary>
    public string? Detail { get; init; }

    /// <summary>Absolute path of <see cref="File"/> for opening it in an editor; null when it is not a file.</summary>
    public string? FullPath { get; init; }

    public string Key { get; init; } = File;

    /// <summary><see cref="File"/> with <c>:line:column</c> when known.</summary>
    public string Location => Line <= 0 ? File : Column <= 0 ? $"{File}:{Line}" : $"{File}:{Line}:{Column}";

    public string OutcomeText => Outcome switch
    {
        HotReloadOutcome.Applied => "ok",
        HotReloadOutcome.Failed => "failed",
        HotReloadOutcome.NeedsRestart => "restart",
        _ => "info",
    };
}
#endif
