using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core.Scenes;

namespace ZEngine.Tests;

/// <summary>The audio layer above the backend (D28): .sound texts, hot reload, limits, zones, automatic echo. No native library needed.</summary>
public sealed class AudioTests
{
    [Fact]
    public void SoundTextsReadStrictlyWithFileAndLine()
    {
        var text = OfflineAudio.Sound("steps/wet.wav", "bus = ambient", "pitch_max = 1.5", "attenuation = linear");
        var sound = SoundDefinition.Parse("a.sound", text);
        Assert.Equal("steps/wet.wav", sound.File);
        Assert.Equal(AudioBus.Ambient, sound.Bus);
        Assert.Equal((1f, 1.5f), (sound.PitchMin, sound.PitchMax));
        Assert.Equal(new Attenuation(AttenuationModel.Linear, 1f, 100f, 1f), sound.Attenuation);

        Fails(text.Replace("bus = ambient", "bus = ambiance"), "a.sound:2: 'bus' must be one of: music, ambient, effects, interface");
        Fails(text.Replace("volume_max = 1\n", "volume_max = 0.5\n"), "a.sound:4: 'volume_max' must be a number from 1 to 1");
        Fails(text.Replace("max_instances = 8", "max_instances = 0"), "a.sound:13: 'max_instances' must be a whole number from 1 to 64");
        Fails(text.Replace("pitch_min = 1", "pitch_min = NaN"), "a.sound:5: 'pitch_min'");
        Fails(text + "volum = 1\n", "a.sound:14: 'volum' is not a known key here");
        Fails(text.Replace("loop = 0\n", ""), "a.sound: missing key 'loop'");
        Fails(text.Replace("loop = 0", "loop 0"), "a.sound:12: expected 'key = value'");
        Fails(OfflineAudio.Sound("gen:sinus 440 1"), "a.sound:1: 'file' must be gen:sine");

        static void Fails(string text, string message) => Assert.StartsWith(message, Assert.Throws<FormatException>(() => SoundDefinition.Parse("a.sound", text)).Message);
    }

    [Fact]
    public void BankReloadsAndKeepsThePreviousVersionOnErrors()
    {
        using var rig = new FakeRig(("a", OfflineAudio.Sound("gen:ping 500 0.1")));
        var path = Path.Combine(rig.Folder, "a.sound");
        var sound = rig.Bank.Find("a")!;
        Assert.False(rig.Bank.Poll());

        File.WriteAllText(path, OfflineAudio.Sound("gen:ping 500 0.1", "max_instances = 3"));
        // Same length, and written within the resolution of file times: no editor saves that fast, so move the time on.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(1));
        Assert.True(rig.Bank.Poll());
        Assert.Same(sound, rig.Bank.Find("a"));
        Assert.Equal(3, sound.Definition.MaxInstances);

        File.WriteAllText(path, OfflineAudio.Sound("missing.wav", "max_instances = 5"));
        Assert.False(rig.Bank.Poll());
        Assert.False(rig.Bank.Poll());
        Assert.Equal(1, rig.Bank.ErrorCount);
        Assert.Contains("a.sound:1: 'file' names a file that does not exist", rig.Log.ToString());
        Assert.Equal(3, sound.Definition.MaxInstances);

        File.WriteAllText(Path.Combine(rig.Folder, "b.sound"), OfflineAudio.Sound("gen:noise 0.1"));
        File.Delete(path);
        Assert.True(rig.Bank.Poll());
        Assert.Null(rig.Bank.Find("a"));
        Assert.NotNull(rig.Bank.Find("b"));
        rig.Bank.Dispose();
        Assert.Equal(0, rig.Backend.LiveSamples);
    }

    [Fact]
    public void PastTheInstanceLimitTheLeastAudibleGivesWay()
    {
        using var rig = new FakeRig(("a", OfflineAudio.Sound("gen:ping 500 0.1", "max_instances = 2")));
        var near = rig.System.Play("a", 0, 0, At(2f));
        var far = rig.System.Play("a", 1, 0, At(20f));
        var middle = rig.System.Play("a", 2, 0, At(5f));
        Assert.True(rig.System.IsPlaying(near));
        Assert.False(rig.System.IsPlaying(far));
        Assert.True(rig.System.IsPlaying(middle));
        Assert.Equal(2, rig.System.ActiveVoices);

        // Quieter than everything playing: not started, nothing stopped.
        Assert.False(rig.System.IsPlaying(rig.System.Play("a", 3, 0, At(30f))));
        Assert.True(rig.System.IsPlaying(near) && rig.System.IsPlaying(middle));

        // Equally loud: the oldest gives way.
        var again = rig.System.Play("a", 4, 0, At(5f));
        Assert.False(rig.System.IsPlaying(middle));
        Assert.True(rig.System.IsPlaying(again));
    }

    [Fact]
    public void TotalVoicesAreLimitedToo()
    {
        using var rig = new FakeRig(("a", OfflineAudio.Sound("gen:ping 500 0.1")), ("b", OfflineAudio.Sound("gen:ping 600 0.1")));
        for (var i = 0; i < 100; i++)
        {
            rig.System.Play(i % 2 == 0 ? "a" : "b", i, 0, At(2f));
            Assert.InRange(rig.System.ActiveVoices, 0, rig.System.MaxVoices);
        }
        Assert.Equal(rig.System.MaxVoices, rig.System.ActiveVoices);
        rig.System.Update(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, 1f / 60f);
        Assert.Equal(rig.System.MaxVoices, rig.Backend.Voices.Count);
    }

    [Fact]
    public void DeadVoiceIdsDoNothing()
    {
        using var rig = new FakeRig(("a", OfflineAudio.Sound("gen:ping 500 0.1")));
        var first = rig.System.Play("a", 0, 0, At(2f));
        rig.System.Stop(first);
        rig.System.Update(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, 1f / 60f);
        var second = rig.System.Play("a", 1, 0, At(2f));
        Assert.Equal(first.Slot, second.Slot);
        rig.System.Stop(first);
        rig.System.Place(first, At(9f));
        rig.System.Stop(default);
        Assert.True(rig.System.IsPlaying(second));
        Assert.False(rig.System.IsPlaying(rig.System.Play("no such sound", 0, 0, At(2f))));
        rig.System.Play("no such sound", 0, 0, At(2f));
        Assert.Single(rig.Log.ToString().Split('\n'), line => line.Contains("no sound 'no such sound'"));
        rig.System.Post(new SoundEvent("unmapped", 0, 0, Vector3.Zero));
    }

    [Fact]
    public void RandomPitchAndVolumeDependOnlyOnTickSourceAndSound()
    {
        var text = OfflineAudio.Sound("gen:ping 500 0.1", "volume_min = 0.5", "pitch_min = 0.8", "pitch_max = 1.2");
        using var rig = new FakeRig(("a", text), ("b", text));
        var settings = new List<VoiceSettings>();
        foreach (var (name, tick, source) in new[] { ("a", 7L, 1), ("a", 7L, 1), ("a", 8L, 1), ("a", 7L, 2), ("b", 7L, 1) })
        {
            rig.System.Play(name, tick, source, At(2f));
            settings.Add(rig.Backend.Last);
            Assert.InRange(rig.Backend.Last.Pitch, 0.8f, 1.2f);
            Assert.InRange(rig.Backend.Last.Volume, 0.5f, 1f);
        }
        Assert.Equal(settings[0], settings[1]);
        Assert.Equal(4, settings.Select(voice => voice.Pitch).Distinct().Count());
    }

    [Fact]
    public void SceneSourcesKeepPlayingAndFollowReloads()
    {
        using var rig = new FakeRig(("hum", OfflineAudio.Sound("gen:noise 1", "loop = 1")));
        rig.System.SetScene(new AudioScene([], [], [new SoundSource("fan", "hum", new Vector3(1f, 2f, 3f))]), null);
        Frame();
        Frame();
        Assert.Equal(1, rig.System.Started);
        File.WriteAllText(Path.Combine(rig.Folder, "hum.sound"), OfflineAudio.Sound("gen:noise 1", "loop = 1", "volume_min = 0.2", "volume_max = 0.2"));
        rig.System.ReloadSounds();
        Frame();
        Assert.Equal(2, rig.System.Started);
        Assert.Equal(0.2f, rig.Backend.Last.Volume);
        rig.System.SetScene(AudioScene.Empty, null);
        Frame();
        Assert.Empty(rig.Backend.Voices);

        void Frame() => rig.System.Update(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, 1f / 60f);
    }

    [Fact]
    public void SourcesThatStayPlayOnWhenOthersComeAndGo()
    {
        using var rig = new FakeRig(("hum", OfflineAudio.Sound("gen:noise 1", "loop = 1", "max_instances = 4")));
        var fan = new SoundSource("fan", "hum", new Vector3(1f, 2f, 3f));
        var pump = new SoundSource("pump", "hum", new Vector3(4f, 2f, 3f));
        rig.System.SetScene(new AudioScene([], [], [fan]), null);
        Frame();
        rig.System.SetScene(new AudioScene([], [], [pump, fan]), null);
        Frame();
        Assert.Equal(2, rig.System.Started);
        Assert.Equal(2, rig.System.ActiveVoices);
        rig.System.SetScene(new AudioScene([], [], [pump]), null);
        Frame();
        Assert.Equal(2, rig.System.Started);
        Assert.Equal(1, rig.System.ActiveVoices);

        void Frame() => rig.System.Update(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, 1f / 60f);
    }

    [Fact]
    public void ZonesFadeOutsideTheirBoxAndCoverByPriority()
    {
        var volume = new ZoneVolume(new Vector3(0f, 5f, 0f), new Vector3(10f), 4f, 0);
        Assert.Equal(1f, volume.Weight(new Vector3(4.9f, 5f, 0f)));
        Assert.Equal(0.5f, volume.Weight(new Vector3(7f, 5f, 0f)), 1e-5f);
        Assert.Equal(0f, volume.Weight(new Vector3(9f, 5f, 0f)));

        var cave = new ReverbSettings(0.5f, 4f, 0.2f, 0.03f);
        var room = new ReverbSettings(0.2f, 0.5f, 0.4f, 0f);
        var scene = new AudioScene([new ReverbZone("cave", volume, cave), new ReverbZone("room", volume with { Size = new Vector3(2f), Fade = 1f, Priority = 1 }, room)], [], []);
        Assert.Equal(room, Round(ZoneBlend.Reverb(scene.Reverbs.AsSpan(), volume.Center)));
        Assert.Equal(cave, Round(ZoneBlend.Reverb(scene.Reverbs.AsSpan(), volume.Center + new Vector3(4f, 0f, 0f))));
        // Leaving: quieter, same character.
        Assert.Equal(cave with { Wet = 0.25f }, Round(ZoneBlend.Reverb(scene.Reverbs.AsSpan(), new Vector3(7f, 5f, 0f))));
        Assert.Equal(ReverbSettings.Off, ZoneBlend.Reverb(scene.Reverbs.AsSpan(), new Vector3(50f, 5f, 0f)));

        // Between two echoes the louder one gives the delay; their levels cross over.
        EchoZone[] echoes = [new("b", volume with { Center = new Vector3(14f, 5f, 0f) }, false, new EchoSettings(0.4f, 1f, 0.5f)), new("a", volume, false, new EchoSettings(0.4f, 0.2f, 0.5f))];
        Assert.Equal(0.2f, ZoneBlend.Echo(echoes, new Vector3(6f, 5f, 0f)).Delay);
        Assert.Equal(1f, ZoneBlend.Echo(echoes, new Vector3(8f, 5f, 0f)).Delay);

        static ReverbSettings Round(ReverbSettings value) => new(MathF.Round(value.Wet, 4), MathF.Round(value.Decay, 4), MathF.Round(value.Damping, 4), MathF.Round(value.PreDelay, 4));
    }

    [Fact]
    public void AutomaticEchoFollowsTheSizeOfTheSpace()
    {
        var small = EchoEstimator.Estimate(new BoxRoom(new Vector3(6f, 3f, 5f)), Vector3.Zero);
        Assert.Equal(EchoSettings.Off, small.Echo);
        Assert.Equal(1f, small.Enclosure);

        var hall = EchoEstimator.Estimate(new BoxRoom(new Vector3(60f, 14f, 40f)), Vector3.Zero);
        Assert.InRange(hall.FarDistance, 20f, 36f);
        Assert.Equal(2f * hall.FarDistance / EchoEstimator.SpeedOfSound, hall.Echo.Delay, 1e-5f);

        var canyon = EchoEstimator.Estimate(new BoxRoom(new Vector3(200f, 120f, 150f)) { OpenTop = true }, Vector3.Zero);
        Assert.True(canyon.Echo.Delay > hall.Echo.Delay);
        Assert.InRange(canyon.Enclosure, 0.5f, 0.9f);
        Assert.True(canyon.Echo.Decay < hall.Echo.Decay);
        Assert.Equal(canyon, EchoEstimator.Estimate(new BoxRoom(new Vector3(200f, 120f, 150f)) { OpenTop = true }, Vector3.Zero));

        Assert.Equal(default, EchoEstimator.Estimate(new BoxRoom(Vector3.Zero), Vector3.Zero));
    }

    [Fact]
    public void AutomaticZonesAreMeasuredWhenTheSceneIsSet()
    {
        using var rig = new FakeRig();
        var zone = new EchoZone("hall", new ZoneVolume(Vector3.Zero, new Vector3(60f, 14f, 40f), 4f, 0), true, EchoSettings.Off);
        rig.System.SetScene(new AudioScene([], [zone], []), new BoxRoom(zone.Volume.Size));
        rig.System.Update(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, 1f / 60f);
        Assert.True(rig.System.Echo.Mix > 0.2f);
        rig.System.SetScene(new AudioScene([], [zone], []), null);
        rig.System.Update(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, 1f / 60f);
        Assert.Equal(EchoSettings.Off, rig.System.Echo);
        Assert.Contains("no collision geometry", rig.Log.ToString());
    }

    [Fact]
    public void ComponentsBecomeZonesAndSources()
    {
        var registry = TestScenes.Registry;
        var file = SceneFile.Create("a.scene", registry);
        Add("entity.cave", new TransformComponent { Position = new Vector3(1f, 2f, 3f), Rotation = new Vector3(0f, 90f, 0f), Scale = new Vector3(2f) }, new ReverbZoneComponent { Size = new Vector3(4f, 5f, 20f), Fade = 2f, Priority = 1, Preset = ReverbPreset.Cave });
        Add("entity.own", new TransformComponent(), new ReverbZoneComponent { Preset = ReverbPreset.Custom, Wet = 0.7f, Decay = 3f, Damping = 0.1f, PreDelay = 0.2f });
        Add("entity.hall", new TransformComponent(), new EchoZoneComponent { Mix = 0.9f });
        Add("entity.canyon", new TransformComponent(), new EchoZoneComponent { Automatic = false, Mix = 0.5f, Delay = 0.4f, Decay = 0.2f });
        Add("entity.hum", new TransformComponent { Position = Vector3.UnitY }, new SoundSourceComponent { Sound = "testbed/assets/audio/sounds/hum.sound" });
        Add("entity.silent", new TransformComponent(), new SoundSourceComponent());

        var audio = AudioScene.From(Compose());
        Assert.Equal(["cave", "own"], audio.Reverbs.Select(zone => zone.Name));
        Assert.Equal([ReverbPresets.At(ReverbPreset.Cave), new ReverbSettings(0.7f, 3f, 0.1f, 0.2f)], audio.Reverbs.Select(zone => zone.Reverb));
        // Turned by 90 degrees the long side lies along X; the scale of the entity does not count.
        Assert.Equal(1f, audio.Reverbs[0].Volume.Weight(new Vector3(10.9f, 2f, 3f)));
        Assert.Equal(0f, audio.Reverbs[0].Volume.Weight(new Vector3(1f, 2f, 7.1f)));
        Assert.Equal([("canyon", false, new EchoSettings(0.5f, 0.4f, 0.2f)), ("hall", true, EchoSettings.Off)], audio.Echoes.Select(zone => (zone.Name, zone.Automatic, zone.Echo)));
        Assert.True(audio.HasAutomaticEcho);
        Assert.Equal(new SoundSource("hum", "hum", Vector3.UnitY), Assert.Single(audio.Sources));

        Assert.Equal(audio, AudioScene.From(Compose()));
        file.Set("entity.hall", new FieldPath("", "echo_zone", "fade"), "9", null);
        Assert.NotEqual(audio, AudioScene.From(Compose()));

        void Add<T>(string id, TransformComponent place, T component) where T : struct
        {
            file.AddEntity(id);
            file.SetComponent(id, place);
            file.SetComponent(id, component);
        }

        ComposedScene Compose() => ComposedScene.Compose([file], PrefabLibrary.Scan(registry));
    }

    [Fact]
    public void MixTextsReadStrictly() => Assert.StartsWith("m.params: missing key 'audio.volume.music'", Assert.Throws<FormatException>(() => AudioMix.Parse("m.params", "audio.volume.master = 1\naudio.event.foot = a")).Message);

    /// <summary>The committed audio texts load without errors, and every event of a game's mix names a sound of that game.</summary>
    [Fact]
    public void CommittedAudioFilesAreValid()
    {
        var folder = Path.Combine(TestRepo.Root, "testbed", "assets", "audio");
        var log = new StringWriter();
        using var backend = new FakeBackend();
        using var bank = new SoundBank(backend, Path.Combine(folder, "sounds"), log);
        Assert.True(bank.ErrorCount == 0 && bank.Count > 0, log.ToString());
        var demo = AudioScene.From(ComposedScene.Load(Path.Combine(folder, "demo.scene"), PrefabLibrary.Scan(TestScenes.Registry)));
        Assert.Equal((4, 2, 0), (demo.Reverbs.Length, demo.Echoes.Length, demo.Sources.Length));
        var mixes = Directory.GetFiles(Path.Combine(TestRepo.Root, "games"), "mix.params", SearchOption.AllDirectories);
        Assert.NotEmpty(mixes);
        foreach (var path in mixes)
        {
            using var own = new SoundBank(backend, Path.Combine(Path.GetDirectoryName(path)!, "sounds"), log);
            Assert.True(own.ErrorCount == 0 && own.Count > 0, log.ToString());
            var mix = AudioMix.Parse(path, File.ReadAllText(path));
            string[] named = mix.Rain == null ? [.. mix.Events.Values] : [.. mix.Events.Values, mix.Rain.Open, mix.Rain.Roof];
            Assert.All(named, sound => Assert.NotNull(own.Find(sound)));
            var music = new MusicBank(Path.Combine(Path.GetDirectoryName(path)!, "music"), own, log);
            Assert.True(music.ErrorCount == 0, log.ToString());
            Assert.True(mix.Track.Length == 0 || music.Tracks.Any(track => track.Name == mix.Track), $"{path}: no track '{mix.Track}'");
        }
    }

    [Fact]
    public void NullBackendPlaysNothingAndAllocatesNothing()
    {
        string[] folders = [Path.Combine(TestRepo.Root, "games", "Proto", "assets", "audio", "sounds"), Path.Combine(TestRepo.Root, "testbed", "assets", "audio", "sounds")];
        using var backend = new NullAudioBackend();
        using var bank = new SoundBank(backend, folders, TextWriter.Null);
        using var system = new AudioSystem(backend, bank, TextWriter.Null);
        system.SetMix(AudioMix.Default with { Events = new Dictionary<string, string> { ["foot"] = "footstep" } });
        system.SetScene(new AudioScene([], [], [new SoundSource("hum", "demo_noise", Vector3.One)]), null);
        var tick = 0L;
        Frame();
        Assert.Equal(0.0, ManagedAllocation.PerFrame(59, _ => Frame()));
        Assert.Equal(0, system.ActiveVoices);

        void Frame()
        {
            system.Post(new SoundEvent("foot", tick++, 0, Vector3.UnitX));
            system.Update(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, 1f / 60f);
        }
    }

    private static VoicePlacement At(float distance) => new(new Vector3(0f, 0f, -distance));

    /// <summary>Rays from inside an axis-aligned box around the origin; no size = open space.</summary>
    private sealed class BoxRoom(Vector3 size) : IAudioRaycast
    {
        public bool OpenTop { get; init; }

        public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out float distance)
        {
            distance = float.MaxValue;
            var up = false;
            for (var axis = 0; axis < 3; axis++)
            {
                if (direction[axis] == 0f || size[axis] == 0f)
                    continue;
                var along = (size[axis] * 0.5f * MathF.Sign(direction[axis]) - origin[axis]) / direction[axis];
                if (along >= distance)
                    continue;
                distance = along;
                up = axis == 1 && direction.Y > 0f;
            }
            return distance <= maxDistance && !(up && OpenTop);
        }
    }

    /// <summary>Records what the system asks for. Voices play until stopped.</summary>
    private sealed class FakeBackend : IAudioBackend
    {
        private nint _next;

        public Dictionary<nint, bool> Voices { get; } = [];

        public VoiceSettings Last { get; private set; }

        public int LiveSamples { get; private set; }

        public string Name => "fake";

        public AudioFeatures Features => AudioFeatures.None;

        public SampleHandle CreateSample(ReadOnlySpan<float> frames, int channels, int sampleRate)
        {
            LiveSamples++;
            return new SampleHandle(++_next);
        }

        public SampleHandle DecodeSample(ReadOnlySpan<byte> file) => CreateSample([], 1, 1);

        public SampleHandle StreamSample(ReadOnlySpan<byte> file) => CreateSample([], 1, 1);

        public long LengthOf(SampleHandle sample) => 0;

        public long Time => 0;

        public int MixRate => 48000;

        public void SetVolume(VoiceHandle voice, float volume) => Assert.True(Voices.ContainsKey(voice.Value));

        public void SetOcclusion(in OcclusionSettings occlusion)
        {
        }

        public void ReleaseSample(SampleHandle sample)
        {
            if (sample.IsValid)
                LiveSamples--;
        }

        public VoiceHandle Play(SampleHandle sample, in VoiceSettings settings, in VoicePlacement placement)
        {
            Last = settings;
            Voices.Add(++_next, true);
            return new VoiceHandle(_next);
        }

        public void Place(VoiceHandle voice, in VoicePlacement placement) => Assert.True(Voices.ContainsKey(voice.Value));

        public void Stop(VoiceHandle voice, int fadeMilliseconds) => Voices[voice.Value] = false;

        public bool IsFinished(VoiceHandle voice) => !Voices[voice.Value];

        public void Free(VoiceHandle voice) => Assert.True(Voices.Remove(voice.Value));

        public void SetListener(in AudioListener listener)
        {
        }

        public void SetMasterVolume(float volume)
        {
        }

        public void SetBusVolume(AudioBus bus, float volume)
        {
        }

        public void SetBusPaused(AudioBus bus, bool paused)
        {
        }

        public void SetReverb(in ReverbSettings reverb)
        {
        }

        public void SetEcho(in EchoSettings echo)
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeRig : IDisposable
    {
        public FakeRig(params (string Name, string Text)[] sounds)
        {
            Folder = Directory.CreateTempSubdirectory("zengine-audio-").FullName;
            foreach (var (name, text) in sounds)
                File.WriteAllText(Path.Combine(Folder, name + ".sound"), text);
            Bank = new SoundBank(Backend, Folder, Log);
            System = new AudioSystem(Backend, Bank, Log, 12);
        }

        public string Folder { get; }

        public StringWriter Log { get; } = new();

        public FakeBackend Backend { get; } = new();

        public SoundBank Bank { get; }

        public AudioSystem System { get; }

        public void Dispose()
        {
            System.Dispose();
            Bank.Dispose();
            Directory.Delete(Folder, true);
        }
    }
}
