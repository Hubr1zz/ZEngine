using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core;
using ZEngine.Core.Scenes;
using ZEngine.Render;
using ZEngine.Simulation;

namespace ZEngine.Runtime;

/// <summary>
/// Sound of a window run: opens the playback device (or the silent null backend), loads the <c>audio/</c> folder of the
/// game's assets (<c>sounds/*.sound</c>, <c>music/*.music</c>, <c>mix.params</c>) and the sounds of the other content folders, takes zones and
/// sources from the scene's components and follows the camera; the events of each tick reach <see cref="System"/> through
/// the play session's <see cref="Presentation"/>. The texts hot
/// reload; a file with an error is reported as <c>file:line: problem</c> and the previous version stays.
/// </summary>
public sealed class AudioHost : IDisposable
{
    private const double PollSeconds = 0.5;

    private readonly IAudioBackend _backend;
    private readonly SoundBank _bank;
    private readonly AudioTextFile<AudioMix> _mix;
    private RegionAudio? _regions;
    private IAudioRaycast? _walls;
    private WorldStream? _stream;
    private int _streamVersion;
    private double _sincePoll;

    /// <summary>The audio folder inside a content folder.</summary>
    public const string Folder = "audio";

    /// <param name="contentFolders">The content folders (<see cref="SceneHost.ContentFolders"/>): sounds come from all of them, the mix from the first, the game's.</param>
    /// <param name="silent">No playback device: everything runs, nothing is heard.</param>
    public AudioHost(IReadOnlyList<string> contentFolders, bool silent = false)
    {
        _backend = silent ? new NullAudioBackend() : MiniaudioBackend.CreateOrNull(Console.Out);
        _bank = new SoundBank(_backend, [.. contentFolders.Select(folder => Path.Combine(folder, Folder, "sounds"))], Console.Out);
        var music = new MusicBank(Path.Combine(contentFolders[0], Folder, "music"), _bank, Console.Out);
        System = new AudioSystem(_backend, _bank, Console.Out, music: music);
        _mix = new AudioTextFile<AudioMix>(Path.Combine(contentFolders[0], Folder, "mix.params"), AudioMix.Parse, AudioMix.Default, System.SetMix);
        Console.WriteLine($"audio: {_backend.Name}; {_bank.Count} sound(s), {music.Tracks.Count} track(s) of music");
    }

    public AudioSystem System { get; }

    /// <summary>What automatic echo zones are measured with: the collision geometry of the world being played (in a streamed one: what is active), else the meshes of the scene.</summary>
    public static IAudioRaycast WallsOf(World? world, Scene scene)
    {
        if (world?.Get<WorldStream>() is { } stream)
            return new SurfaceRaycast(stream);
        if (world?.Get<CreatureField>() is { } field)
            return new SurfaceRaycast(field.Collision.CreateQuery());
        return new MeshRaycast(scene);
    }

    /// <summary>Plays the zones and sources of a scene; those of a world come and go with its regions (<see cref="RegionAudio"/>).</summary>
    /// <param name="stream">The streamed world being played; automatic echo zones are measured again as its cells change.</param>
    public void Show(ComposedScene scene, IAudioRaycast walls, WorldStream? stream = null)
    {
        _regions = new RegionAudio(scene);
        _walls = walls;
        _stream = stream;
        var audio = AudioScene.From(scene);
        Console.WriteLine($"audio: {audio.Reverbs.Length} reverb and {audio.Echoes.Length} echo zone(s), {audio.Sources.Length} source(s)");
    }

    /// <summary>Once per frame, after the ticks: the camera is the listener.</summary>
    public void Update(CameraPose camera, double deltaSeconds, bool paused)
    {
        if (_regions?.Update(camera.Position) == true)
        {
            System.SetScene(_regions.Heard, _walls);
            _streamVersion = _stream?.ActiveVersion ?? 0;
        }
        else if (_stream != null && _stream.ActiveVersion != _streamVersion)
        {
            _streamVersion = _stream.ActiveVersion;
            if (_regions!.Heard.HasAutomaticEcho)
                System.MeasureEchoes(_walls);
        }
        System.SetPaused(paused);
        System.Update(camera.Position, MathUtil.ForwardFromYawPitch(camera.Yaw, camera.Pitch), MathUtil.ForwardFromYawPitch(camera.Yaw, camera.Pitch + MathF.PI * 0.5f), (float)deltaSeconds);
        Poll(deltaSeconds);
    }

    /// <summary>Follows changes of the .sound files and the mix on disk.</summary>
    public void Poll(double deltaSeconds)
    {
        _sincePoll += deltaSeconds;
        if (_sincePoll < PollSeconds)
            return;
        _sincePoll = 0;
        System.ReloadSounds();
        _mix.Poll();
    }

    public void Dispose()
    {
        System.Dispose();
        _bank.Dispose();
        _backend.Dispose();
    }
}

/// <summary>One parsed text file applied on load and again whenever it changes; a missing file means <c>fallback</c>.</summary>
internal sealed class AudioTextFile<T>
{
    private readonly string _path;
    private readonly Func<string, string, T> _parse;
    private readonly T _fallback;
    private readonly Action<T> _apply;
    private (DateTime Time, long Length) _stamp;

    public AudioTextFile(string path, Func<string, string, T> parse, T fallback, Action<T> apply)
    {
        _path = path;
        _parse = parse;
        _fallback = fallback;
        _apply = apply;
        Current = fallback;
        _stamp = Stamp();
        Load();
    }

    public T Current { get; private set; }

    public void Poll()
    {
        var stamp = Stamp();
        if (stamp == _stamp)
            return;
        _stamp = stamp;
        if (Load())
            Console.WriteLine($"audio reloaded: {_path}");
    }

    private bool Load()
    {
        try
        {
            Current = File.Exists(_path) ? _parse(_path, File.ReadAllText(_path)) : _fallback;
        }
        catch (FormatException e)
        {
            Console.WriteLine($"audio error: {e.Message} (keeping the previous version)");
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Still being written by an editor: try again at the next poll.
            _stamp = default;
            return false;
        }
        _apply(Current);
        return true;
    }

    private (DateTime Time, long Length) Stamp()
    {
        var info = new FileInfo(_path);
        if (!info.Exists)
            return (DateTime.MinValue, -1);
        return (info.LastWriteTimeUtc, info.Length);
    }
}
