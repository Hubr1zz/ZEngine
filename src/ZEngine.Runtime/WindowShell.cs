using ZEngine.Core;
using ZEngine.Platform;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>What <see cref="WindowRun"/> has built when it calls <see cref="WindowShell.Attach"/>.</summary>
public sealed class WindowContext
{
    public required RunOptions Options { get; init; }

    public required IGame Game { get; init; }

    /// <summary>The content root, or null.</summary>
    public required string? Root { get; init; }

    /// <summary>Full path of the folder screenshots, feedback entries and logs go to.</summary>
    public required string OutDirectory { get; init; }

    public required Window Window { get; init; }

    public required GpuDevice Gpu { get; init; }

    public required RenderTarget Target { get; init; }

    public required Renderer Renderer { get; init; }

    public required RenderSettings Settings { get; init; }

    /// <summary>The atmosphere profiles of <see cref="Settings"/>.</summary>
    public required AtmosphereSource Atmosphere { get; init; }

    public required string? ParamsPath { get; init; }

    /// <summary>The watcher of <see cref="ParamsPath"/>, or null.</summary>
    public required ParamWatcher? Params { get; init; }

    /// <summary>Applies a parameter file the way hot reload does.</summary>
    public required Action<ParamFile> ApplyParams { get; init; }

    /// <summary>The play session, or null when the window only shows a scene.</summary>
    public required PlaySession? Session { get; init; }

    public required StreamSession? Stream { get; init; }
}

/// <summary>
/// What a shell adds to the window loop of <see cref="WindowRun"/>: development tools, hot reload, UI scripts. The runtime
/// itself knows none of them; a game's exe runs without a shell. The members are called in the order they stand here, the
/// per-frame ones once per frame.
/// </summary>
public abstract class WindowShell
{
    /// <summary>Something else than a person drives the run: the render clock is fixed and the player's settings file is left alone.</summary>
    public virtual bool Automated => false;

    /// <summary>Before the <see cref="Renderer"/> is built.</summary>
    public virtual void BeforeRenderer(string? root)
    {
    }

    /// <summary>The window, the renderer and the play session exist; sound and the game's menu do not yet.</summary>
    public virtual void Attach(WindowContext context)
    {
    }

    /// <summary>First thing in a frame, before the window's events are read. Returns the file name of a picture of this frame the shell wants, or null.</summary>
    /// <param name="menu">The game's menu, or null.</param>
    public virtual string? BeginFrame(int frame, double runSeconds, GameMenu? menu) => null;

    /// <summary>The shell ends the run.</summary>
    public virtual bool QuitRequested => false;

    /// <summary>The loop reloaded the palettes.</summary>
    public virtual void PalettesReloaded(PaletteSource palettes)
    {
    }

    /// <summary>After the loop looked for changed parameter, palette and scene files.</summary>
    public virtual void Poll()
    {
    }

    /// <summary>With the seconds since the last frame, before the camera and the simulation move. True ends the run at once (a restart).</summary>
    /// <param name="camera">The free camera.</param>
    public virtual bool Update(double seconds, CameraPose camera) => false;

    /// <summary>The shell has the keyboard (a panel is open): simulation, camera and the game's menu stand still.</summary>
    public virtual bool HoldsInput => false;

    /// <summary>After the play session ran this frame's ticks. True asks for a feedback entry, like F9.</summary>
    public virtual bool AfterSimulation() => false;

    /// <summary>
    /// Before the frame is drawn. <paramref name="shot"/> is what <see cref="BeginFrame"/> returned; true when the shell
    /// takes that picture itself (with its own UI in it), false leaves it to the loop (the frame without tool UI).
    /// </summary>
    public virtual bool BeforeRender(string? shot) => false;

    /// <summary>After the frame was drawn, or was not (<paramref name="rendered"/> false: no surface texture).</summary>
    /// <param name="view">The camera the frame was drawn with.</param>
    public virtual void AfterRender(CameraPose view, bool rendered)
    {
    }

    /// <summary>A feedback entry was saved. True when the shell shows it (a panel for the note); false leaves the window title to say so.</summary>
    /// <param name="frame">The picture in the entry, or null.</param>
    public virtual bool ShowFeedback(SavedFeedback saved, Readback? frame) => false;

    /// <summary>The game's UI read an edited file again: its path and the error, or null.</summary>
    public virtual void UiReloaded(string path, string? error)
    {
    }

    /// <summary>The loop ended, for whatever reason.</summary>
    public virtual void Closing()
    {
    }

    /// <summary>The shell found something wrong: the run's exit code is an error.</summary>
    public virtual bool Failed => false;
}
