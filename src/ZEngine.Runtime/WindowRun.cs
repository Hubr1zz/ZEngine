using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Platform;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>
/// Window mode: fly camera, hot reload of params, palette and scene text, F12 screenshots, --frames N auto-exit with
/// window.png. When the run plays (<see cref="RunOptions.Play"/>) the simulation runs too (<see cref="PlaySession"/>); F9
/// saves a playtest feedback entry and shows its name in the window title for a moment. Esc and the gamepad's start
/// button then open the game's menu (<see cref="GameMenu"/>); without a play session Esc ends the run.
/// A shell (<see cref="WindowShell"/>) adds what only development has: the tool UI with the feedback panel, shader and
/// code hot reload, UI scripts. Simulation and camera stand still while the shell holds the input or the menu is open.
/// </summary>
public static class WindowRun
{
    private const double FeedbackTitleSeconds = 3;

    /// <param name="content">The loaded scene and what belongs to it; <see cref="RunContent.Finish"/> was called.</param>
    /// <param name="initialCamera">Where the free camera starts (<see cref="RunContent.ResolveCamera"/>).</param>
    /// <param name="title">Name of the program in the window title.</param>
    // A scene with creatures is played with their view or not from its text at all: they would walk about unseen.
    private static bool HasNoCreatures(ComposedScene? source) => source != null && !source.Each<CreatureComponent>().Any();

    public static int Run(RunOptions options, RunContent content, CameraPose initialCamera, string title, WindowShell? shell = null)
    {
        var scene = content.Scene;
        var settings = content.Settings;
        var paramsPath = content.ParamsPath;
        // Palette files to hot reload; none when the scene brings its own palette.
        var palettes = content.OwnPalette ? null : content.Palettes;
        var root = content.Root;
        var creatures = content.Creatures;
        var host = content.Host;
        var game = content.Game;
        var stream = content.Stream;
        var outDir = Path.GetFullPath(options.Out ?? "out");
        title = $"{title} - {scene.Name}";
        using var window = RunWindow.Open(title, options);
        if (options.StartMinimized)
            window.Minimize();
        using var gpu = GpuDevice.Create(new SurfaceSource(window.Hwnd, window.HInstance));
        using var target = RunWindow.CreateTarget(gpu, window, options);
        PlaySession? session = null;
        if (options.Play || creatures != null)
        {
            ReplayScene? source = scene.Source == null ? null : host.Stamp(stream?.Reference ?? ContentPaths.Reference(scene.Source.Files[0].Path, root), scene.Source, stream?.Content.File);
            session = new PlaySession(options, scene, paramsPath, root, creatures, game, source, stream, HasNoCreatures(scene.Source) ? scene.Source : null, stream?.Content.File);
        }
        if (session != null)
            window.OpenGamepads(Console.Out);
        shell?.BeforeRenderer(root);
        // Probe bake inputs (probe.*) changed by hot reload re-bake on the next frame.
        using var renderer = new Renderer(gpu, scene, target.Format, null, content.BakeDirectory(options));
        var camera = new FlyCamera(initialCamera);
        ParamWatcher? watcher = null;
        if (paramsPath != null)
            watcher = new ParamWatcher(paramsPath, Console.Out);
        var sceneWatcher = scene.Source == null || stream != null ? null : new SceneWatcher(host, scene);
        shell?.Attach(new WindowContext { Options = options, Game = game, Root = root, OutDirectory = outDir, Window = window, Gpu = gpu, Target = target, Renderer = renderer, Settings = settings, Atmosphere = content.Atmosphere, ParamsPath = paramsPath, Params = watcher, ApplyParams = ApplyParams, Session = session, Stream = stream });
        using var audio = options.NoAudio || root == null ? null : new AudioHost(host.ContentFolders);
        if (audio != null && scene.Source != null)
        {
            var walls = AudioHost.WallsOf(session?.World, scene);
            var streamed = session?.World.Get<WorldStream>();
            audio.Show(scene.Source, walls, streamed);
            if (sceneWatcher != null)
                sceneWatcher.Reloaded = next => audio.Show(next, walls, streamed);
        }
        if (audio != null && session != null)
            session.Presentation.Audio = audio.System;
        // Scripted and fixed-length runs must not depend on this computer, and keep the fixed render clock so their pictures repeat.
        var automated = shell is { Automated: true } || options.Frames > 0;
        using var menu = session == null ? null : new GameMenu(window, gpu, target.Format, game, root, options, automated, session.PlayerInput.Actions, audio?.System, UiReloaded);
        renderer.GameUi = menu?.Renderer;
        Console.WriteLine($"window: {scene.Name} on {gpu.AdapterName} ({gpu.BackendName}), surface {target.Format}, readback {(target.CanReadBack ? "yes" : "no")}");

        Readback? readback = null;
        var frameIndex = 0;
        var panelWasOpen = false;
        var rendered = 0;
        var screenshots = 0;
        var frameTimes = new List<double>();
        var clock = Stopwatch.GetTimestamp();
        var runStart = clock;
        long? titleResetAt = null;
        var lastRendered = true;
        var loopStart = Stopwatch.GetTimestamp();
        var cpuStart = Process.GetCurrentProcess().TotalProcessorTime;
        try
        {
            while (true)
            {
                var shellShot = shell?.BeginFrame(frameIndex++, Stopwatch.GetElapsedTime(runStart).TotalSeconds, menu);
                window.PumpEvents(FramePacing.IdleWaitMs(IsMinimized(window.Input), lastRendered));
                var input = window.Input;
                if (input.QuitRequested || menu is { QuitRequested: true } || (menu == null && input.WasPressed(Key.Escape)) || shell is { QuitRequested: true })
                    break;
                if (options.ExitAfterSeconds > 0 && Stopwatch.GetElapsedTime(loopStart).TotalSeconds >= options.ExitAfterSeconds)
                    break;
                if (watcher != null && watcher.Poll())
                    ApplyParams(watcher.Current);
                if (palettes != null && palettes.Poll(settings))
                    ReloadPalettes(palettes);
                content.Atmosphere.Poll(settings);
                sceneWatcher?.Poll(scene, renderer);
                shell?.Poll();
                if (input.Resized && input.Width > 0 && input.Height > 0)
                    target.Resize(input.Width, input.Height);

                var now = Stopwatch.GetTimestamp();
                var elapsedSeconds = Stopwatch.GetElapsedTime(clock, now).TotalSeconds;
                clock = now;
                if (shell != null && shell.Update(elapsedSeconds, camera.Pose))
                    break;
                // A panel of the shell and the menu freeze the game: no ticks (so the pause is not in the replay) and no camera motion.
                var panelOpen = shell is { HoldsInput: true };
                if (panelWasOpen && !panelOpen)
                    Console.WriteLine($"feedback: panel closed at tick {session?.Tick}");
                panelWasOpen = panelOpen;
                var paused = panelOpen || menu is { IsOpen: true };
                if (!paused)
                    camera.Update(MapInput(input, menu?.MouseGain ?? Vector2.One), (float)elapsedSeconds, settings.CameraSpeed, settings.CameraSensitivity);
                var pose = camera.Pose;
                if (options.CameraTo != null && options.Frames > 0)
                    pose = Headless.PoseAt(initialCamera, options.CameraTo, rendered, options.Frames);
                if (titleResetAt <= now)
                {
                    window.SetTitle(title);
                    titleResetAt = null;
                }
                var feedback = false;
                if (session != null)
                {
                    session.Paused = paused;
                    session.Update(input, pose, elapsedSeconds);
                    session.ApplyTransforms(renderer);
                    if (session.HasWeather)
                        renderer.SetWeather(session.Weather);
                    renderer.SetNight(session.Day?.Night);
                    pose = session.ViewPose(pose, elapsedSeconds);
                    var asked = shell != null && shell.AfterSimulation();
                    feedback = session.FeedbackRequested(input) || asked;
                }
                audio?.Update(pose, elapsedSeconds, paused);

                if (IsMinimized(input))
                {
                    if (feedback)
                        SaveFeedback(null);
                    lastRendered = true;
                    continue;
                }
                menu?.Update(input, elapsedSeconds, panelOpen);
                var isLast = options.Frames > 0 && rendered + 1 >= options.Frames;
                var screenshot = isLast || input.WasPressed(Key.F12);
                var shellTakesShot = shell != null && shell.BeforeRender(shellShot);
                var plainShot = shellShot != null && !shellTakesShot;
                var capture = (screenshot || feedback || plainShot) && target.CanReadBack;
                if (capture && (readback == null || readback.Width != target.Width || readback.Height != target.Height))
                {
                    readback?.Dispose();
                    readback = new Readback(gpu, target.Width, target.Height);
                }
                renderer.FrameSeconds = automated ? null : elapsedSeconds;
                var stats = renderer.Render(target, pose, settings, capture ? readback : null);
                lastRendered = stats.Rendered;
                shell?.AfterRender(pose, stats.Rendered);
                if (!stats.Rendered)
                {
                    if (feedback)
                        SaveFeedback(null);
                    continue;
                }
                rendered++;
                frameTimes.Add(stats.CpuMs);
                if (feedback)
                    SaveFeedback(capture ? readback : null);
                if (capture && plainShot)
                    WriteShot(shellShot!, readback!);
                if (capture && screenshot)
                {
                    var name = isLast ? "window.png" : $"screenshot-{++screenshots:D3}.png";
                    var path = Path.Combine(outDir, name);
                    PngWriter.Write(path, readback!.Width, readback.Height, readback.Pixels);
                    Console.WriteLine($"captured {path}");
                }
                if (isLast)
                    break;
            }
        }
        finally
        {
            readback?.Dispose();
            shell?.Closing();
        }
        var cpuMs = (Process.GetCurrentProcess().TotalProcessorTime - cpuStart).TotalMilliseconds;
        var wallMs = Stopwatch.GetElapsedTime(loopStart).TotalMilliseconds;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"window: loop cpu {cpuMs:F0} ms over {wallMs:F0} ms ({cpuMs / wallMs:P1} of one core)"));
        session?.PrintSummary();
        if (options.Frames > 0 && !target.CanReadBack)
            Console.Error.WriteLine("warning: surface does not support CopySrc; window.png was not written");
        var average = frameTimes.Count > 0 ? frameTimes.Average() : 0;
        Console.WriteLine($"window: {rendered} frame(s), avg cpu frame {average:F3} ms");
        if (gpu.UnexpectedErrorCount > 0)
        {
            Console.Error.WriteLine($"error: {gpu.UnexpectedErrorCount} wgpu error(s) reported");
            return ExitCodes.RuntimeError;
        }
        if (shell is { Failed: true })
            return ExitCodes.RuntimeError;
        return ExitCodes.Success;

        void ReloadPalettes(PaletteSource source)
        {
            renderer.SetPalettes(source.Current);
            shell?.PalettesReloaded(source);
        }

        // Hot reload and the shell's tuning panel apply parameters the same way.
        void ApplyParams(ParamFile file) => settings.Apply(file, Console.Out);

        void SaveFeedback(Readback? frame)
        {
            var saved = session!.SaveFeedback(outDir, camera.Pose, frame);
            if (saved == null)
                return;
            if (shell != null && shell.ShowFeedback(saved, frame))
                return;
            Console.WriteLine("feedback: add a note in entry.feedback");
            window.SetTitle($"{title} - 已记录反馈 {Path.GetFileName(saved.Directory)}");
            titleResetAt = Stopwatch.GetTimestamp() + (long)(FeedbackTitleSeconds * Stopwatch.Frequency);
        }

        // A picture the shell asked for and does not take itself: the frame as the game shows it.
        void WriteShot(string name, Readback shot)
        {
            var path = Path.Combine(outDir, name);
            PngWriter.Write(path, shot.Width, shot.Height, shot.Pixels);
            Console.WriteLine($"ui-script: captured {path}");
        }

        void UiReloaded(string path, string? error)
        {
            Console.WriteLine(error == null ? $"ui reloaded: {path}" : $"ui error: {error} (keeping the previous version)");
            shell?.UiReloaded(path, error);
        }
    }

    // Width/height 0 covers platforms that report a zero drawable size instead of a minimize event.
    public static bool IsMinimized(Input input) => input.Minimized || input.Width <= 0 || input.Height <= 0;

    private static CameraInput MapInput(Input input, Vector2 mouseGain)
    {
        var move = Vector3.Zero;
        if (input.IsDown(Key.D))
            move.X += 1f;
        if (input.IsDown(Key.A))
            move.X -= 1f;
        if (input.IsDown(Key.E))
            move.Y += 1f;
        if (input.IsDown(Key.Q))
            move.Y -= 1f;
        if (input.IsDown(Key.W))
            move.Z += 1f;
        if (input.IsDown(Key.S))
            move.Z -= 1f;
        return new CameraInput(move, input.MouseDeltaX * mouseGain.X, input.MouseDeltaY * mouseGain.Y, input.IsDown(Key.LeftShift));
    }
}
