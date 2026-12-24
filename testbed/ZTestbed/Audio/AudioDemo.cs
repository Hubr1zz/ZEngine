using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Runtime;
using ZEngine.Simulation;

namespace ZTestbed;

/// <summary>
/// <c>ZTestbed audio-demo [--wav &lt;file&gt;]</c>: a narrated tour for a person's ears (attenuation, circling, Doppler,
/// reverb, echo, footsteps), about a minute and a half. With --wav the same tour is mixed offline into a file instead of
/// being played. Everything goes through <see cref="AudioSystem"/> with the sounds in <c>testbed/assets/audio/sounds</c>
/// (the footsteps: the default game's) and the zones of <c>testbed/assets/audio/demo.scene</c>; <c>tools/listen-audio.ps1</c> is the one-command entry.
/// </summary>
internal static class AudioDemo
{
    public const string Name = "audio-demo";

    private const int StepsPerSecond = 60;
    private const float Step = 1f / StepsPerSecond;

    // Zone positions in demo.scene.
    private static readonly Vector3 Open = new(1000f, 1.6f, 0f);
    private static readonly Vector3 Canyon = new(6000f, 1.6f, 0f);
    private static readonly Vector3 Hall = new(0f, 1.6f, 0f);

    public static int Run(string[] args, string? root)
    {
        if (root == null || args.Length is not (0 or 2) || (args.Length == 2 && args[0] != "--wav"))
        {
            Console.Error.WriteLine($"usage (inside the repository): ZTestbed {Name} [--wav <file.wav>]");
            return ExitCodes.ArgumentError;
        }
        var wav = args.Length == 2 ? Path.GetFullPath(args[1]) : null;
        using var backend = MiniaudioBackend.TryCreate(wav != null, out var error);
        if (backend == null)
        {
            Console.Error.WriteLine($"error: {error}");
            return ExitCodes.RuntimeError;
        }
        var folder = Path.Combine(root, TestContent.Folder, "audio");
        // The footsteps are a game's sound; the rest is the testbed's own.
        GameCatalog.TryCreate(GameCatalog.Default, out var game);
        string[] sounds = [Path.Combine(folder, "sounds"), Path.Combine(root, game!.AssetRoot, "audio", "sounds")];
        using var bank = new SoundBank(backend, sounds, Console.Out);
        using var audio = new AudioSystem(backend, bank, Console.Out);
        using var hall = new TerrainCollision(new Terrain(HallGeometry()));
        var scene = ComposedScene.Load(Path.Combine(folder, "demo.scene"), PrefabLibrary.Scan(Registry()));
        audio.SetScene(AudioScene.From(scene), new SurfaceRaycast(hall));
        var stage = new Stage(audio, backend, wav != null ? [] : null);
        Console.WriteLine($"audio: {backend.Name}");
        Tour(stage);
        if (wav != null)
        {
            WavFile.Write(wav, stage.Recording, MiniaudioBackend.Channels, MiniaudioBackend.SampleRate);
            Console.WriteLine($"wrote {wav}");
        }
        return bank.ErrorCount == 0 ? ExitCodes.Success : ExitCodes.RuntimeError;
    }

    private static ComponentRegistry Registry()
    {
        var registry = new ComponentRegistry();
        CoreComponents.Register(registry);
        AudioComponents.Register(registry);
        return registry;
    }

    private static void Tour(Stage stage)
    {
        stage.Say("1/6 距离衰减：声音在正前方，从 1 米退到 40 米，再回来。应当平滑变小再变大，始终在正中间。");
        stage.Move(Open);
        stage.Loop("demo_noise", 10f, t => new Vector3(0f, 0f, -1f - 39f * (1f - MathF.Abs(t / 5f - 1f))));

        stage.Say("2/6 环绕：声音绕你转两圈，依次经过前、右、后、左。前后听起来差不多是正常的（还没有 HRTF）。");
        stage.Loop("demo_ping", 12f, t => Circle(t / 6f, 4f));

        stage.Say("3/6 多普勒：一个持续的音从左边以 30 米/秒驶过到右边，共两次。靠近时偏高，经过身边时落下去。");
        for (var pass = 0; pass < 2; pass++)
            stage.Loop("demo_engine", 5f, t => new Vector3(-75f + 30f * t, 0f, -4f));

        foreach (var (position, text) in new[] { (1000f, "空旷，没有混响"), (2000f, "小房间"), (3000f, "大厅"), (4000f, "洞穴"), (5000f, "管道") })
        {
            stage.Say($"4/6 混响：{text}。");
            stage.Move(Open with { X = position });
            stage.Knock(3, 1f);
            stage.Wait(1.5f);
        }
        stage.Say("4/6 混响：从洞外 20 米走进洞里，尾音应当逐渐变长变响，没有突变。");
        stage.Walk(new Vector3(4000f, 1.6f, 45f), new Vector3(4000f, 1.6f, 0f), 8f, 0.6f);
        stage.Wait(3f);

        stage.Say("5/6 回声：手动设置的峡谷，每次敲击后每隔 0.5 秒重复一次，逐次变轻。");
        stage.Move(Canyon);
        stage.Knock(2, 3f);
        stage.Say("5/6 回声：自动模式，按 60 x 40 米大厅的碰撞几何估算，延迟应当短一些、收得更快。");
        stage.Move(Hall);
        stage.Knock(3, 1.5f);

        stage.Say("6/6 脚步：一圈脚步，每一步的音高和音量略有不同。");
        stage.Move(Open);
        for (var i = 0; i < 24; i++)
        {
            stage.Play("footstep", Circle(i / 24f, 2.5f) - new Vector3(0f, 1.6f, 0f));
            stage.Wait(0.25f);
        }
        stage.Wait(0.5f);
        stage.Say("结束。");
    }

    /// <summary>Clockwise seen from above, starting in front.</summary>
    private static Vector3 Circle(float turns, float radius) => new(radius * MathF.Sin(turns * MathF.Tau), 0f, -radius * MathF.Cos(turns * MathF.Tau));

    /// <summary>A closed hall, 60 x 14 x 40 m inside, around the origin.</summary>
    private static TerrainDesc HallGeometry()
    {
        ImmutableArray<TerrainBlock> walls =
        [
            new(new Vector3(31f, 7f, 0f), new Vector3(2f, 18f, 46f)),
            new(new Vector3(-31f, 7f, 0f), new Vector3(2f, 18f, 46f)),
            new(new Vector3(0f, 7f, 21f), new Vector3(66f, 18f, 2f)),
            new(new Vector3(0f, 7f, -21f), new Vector3(66f, 18f, 2f)),
            new(new Vector3(0f, 15f, 0f), new Vector3(66f, 2f, 46f)),
        ];
        return new TerrainDesc { Size = 80f, Cell = 4f, Blocks = walls };
    }

    /// <summary>Moves time forward for the tour: in step with the clock, or into <see cref="Recording"/> as fast as possible.</summary>
    private sealed class Stage(AudioSystem audio, MiniaudioBackend backend, List<float>? recording)
    {
        private readonly float[] _block = new float[MiniaudioBackend.SampleRate / StepsPerSecond * MiniaudioBackend.Channels];
        private readonly long _start = Stopwatch.GetTimestamp();
        private Vector3 _listener;
        private long _steps;

        public float[] Recording => [.. recording ?? []];

        public void Say(string text) => Console.WriteLine($"[{_steps / StepsPerSecond / 60}:{_steps / StepsPerSecond % 60:D2}] {text}");

        public void Move(Vector3 listener)
        {
            _listener = listener;
            Wait(0.3f);
        }

        public void Wait(float seconds)
        {
            for (var left = seconds; left > Step * 0.5f; left -= Step)
                Advance();
        }

        /// <param name="offset">From the listener.</param>
        public VoiceId Play(string sound, Vector3 offset) => audio.Play(sound, _steps, 0, new VoicePlacement(_listener + offset));

        /// <param name="path">Offset from the listener over time in seconds; the velocity follows from it.</param>
        public void Loop(string sound, float seconds, Func<float, Vector3> path)
        {
            var voice = audio.Play(sound, _steps, 0, new VoicePlacement(_listener + path(0f), (path(Step) - path(0f)) / Step));
            for (var t = 0f; t < seconds; t += Step)
            {
                audio.Place(voice, new VoicePlacement(_listener + path(t), (path(t + Step) - path(t)) / Step));
                Advance();
            }
            audio.Stop(voice);
            Wait(0.7f);
        }

        public void Knock(int times, float interval)
        {
            for (var i = 0; i < times; i++)
            {
                Play("demo_knock", new Vector3(0f, 0f, -2f));
                Wait(interval);
            }
        }

        public void Walk(Vector3 from, Vector3 to, float seconds, float knockInterval)
        {
            _listener = from;
            var nextKnock = 0f;
            for (var t = 0f; t < seconds; t += Step)
            {
                _listener = Vector3.Lerp(from, to, t / seconds);
                if (t >= nextKnock)
                {
                    Play("demo_knock", new Vector3(0f, 0f, -2f));
                    nextKnock += knockInterval;
                }
                Advance();
            }
        }

        private void Advance()
        {
            _steps++;
            audio.Update(_listener, -Vector3.UnitZ, Vector3.UnitY, Step);
            if (recording != null)
            {
                backend.Render(_block);
                recording.AddRange(_block);
                return;
            }
            var ahead = _steps * (double)Step - Stopwatch.GetElapsedTime(_start).TotalSeconds;
            if (ahead > 0)
                Thread.Sleep((int)(ahead * 1000));
        }
    }
}
