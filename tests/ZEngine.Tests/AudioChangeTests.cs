using System.Numerics;
using System.Text;
using ZEngine.Audio;
using ZEngine.Core.Scenes;

namespace ZEngine.Tests;

/// <summary>What changes while sound plays (docs/音频.md 第 9 节), measured in the mix: sources, walls, rain, music.</summary>
public sealed class AudioChangeTests
{
    private const string Situation = "test.danger";

    private static readonly string Hum = OfflineAudio.Sound("gen:sine 480 1", "loop = 1", "distance_max = 20");
    private static readonly string Hiss = OfflineAudio.Sound("gen:sine 6000 1", "loop = 1", "attenuation = none", "bus = ambient");

    private static AudioMix Mix => AudioMix.Default with { Occlusion = new OcclusionSettings(900f, 0.5f, 0.15f) };

    /// <summary>One solid wall, a plane with an extent, or whatever <paramref name="hit"/> says.</summary>
    private sealed class Walls(Func<Vector3, Vector3, float?> hit) : IAudioRaycast
    {
        public int Rays { get; private set; }

        public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out float distance)
        {
            Rays++;
            distance = hit(origin, direction) ?? float.MaxValue;
            return distance <= maxDistance;
        }

        /// <summary>A wall at z = -2 covering x below <paramref name="edge"/>.</summary>
        public static Walls Ahead(float edge) => new((origin, way) =>
        {
            var along = (-2f - origin.Z) / way.Z;
            return along > 0f && origin.X + way.X * along < edge ? along : null;
        });

        public static Walls Roof(float height) => new((origin, way) => way.Y > 0f ? (height - origin.Y) / way.Y : null);
    }

    [MiniaudioFact]
    public void ASourceIsSwitchedAndDimmedWhileItPlays()
    {
        using var audio = new OfflineAudio(("hum", Hum));
        audio.System.SetScene(new AudioScene([], [], [new SoundSource("fan", "hum", new Vector3(0f, 0f, -1f))]), null);
        var full = Level(audio);
        Assert.True(full > 0.1f);
        audio.System.ChangeSource("fan", new SourceState(null, 0.25f, null, default, false));
        Assert.Equal(0.25f, Level(audio) / full, 0.01f);
        Assert.Equal(1, audio.System.Started);
        audio.System.ChangeSource("fan", new SourceState(false, 1f, null, default, false));
        Assert.Equal(0f, Level(audio));
        Assert.Equal(0, audio.System.ActiveVoices);
        audio.System.ChangeSource("fan", SourceState.AsWritten);
        Assert.Equal(1f, Level(audio) / full, 0.01f);

        audio.System.ChangeSource("fun", new SourceState(false, 1f, null, default, false));
        audio.Run(0.1f);
        Assert.Contains("entity.fun is no sound source", audio.Log.ToString());
    }

    [MiniaudioFact]
    public void ASourceThatStartsOffWaitsForTheGame()
    {
        using var audio = new OfflineAudio(("hum", Hum));
        audio.System.SetScene(new AudioScene([], [], [new SoundSource("fan", "hum", new Vector3(0f, 0f, -1f)) { On = false }]), null);
        Assert.Equal(0f, Level(audio));
        audio.System.ChangeSource("fan", new SourceState(true, 1f, null, default, false));
        Assert.True(Level(audio) > 0.1f);
    }

    [MiniaudioFact]
    public void AMovingSourceGoesAlongAndIsLetGoFarAway()
    {
        using var audio = new OfflineAudio(("hum", Hum));
        audio.System.SetScene(new AudioScene([], [], [new SoundSource("cart", "hum", default) { Moves = true }]), null);
        At(5f);
        var right = audio.Run(0.4f);
        Assert.True(OfflineAudio.Rms(right, 1, 0.2f, 0.4f) > 3f * OfflineAudio.Rms(right, 0, 0.2f, 0.4f));
        At(-5f);
        var left = audio.Run(0.4f);
        Assert.True(OfflineAudio.Rms(left, 0, 0.2f, 0.4f) > 3f * OfflineAudio.Rms(left, 1, 0.2f, 0.4f));
        At(21.5f);
        audio.Run(0.2f);
        Assert.Equal(1, audio.System.ActiveVoices);
        At(22.5f);
        audio.Run(0.2f);
        Assert.Equal(0, audio.System.ActiveVoices);
        At(21.5f);
        audio.Run(0.2f);
        Assert.Equal(0, audio.System.ActiveVoices);
        At(20f);
        audio.Run(0.2f);
        Assert.Equal(1, audio.System.ActiveVoices);

        void At(float x) => audio.System.ChangeSource("cart", new SourceState(null, 1f, new Vector3(x, 0f, 0f), default, false));
    }

    [MiniaudioFact]
    public void AWallTakesTheTrebleAndPartOfTheVolume()
    {
        foreach (var (pitch, low, high) in new[] { (100, 0.45f, 0.51f), (6000, 0f, 0.02f) })
        {
            using var audio = new OfflineAudio(("tone", OfflineAudio.Sound($"gen:sine {pitch} 1", "loop = 1")));
            audio.System.SetMix(Mix);
            var voice = audio.System.Play("tone", 0, 0, new VoicePlacement(new Vector3(0f, 0f, -4f)));
            var free = Level(audio);
            audio.System.Walls = Walls.Ahead(100f);
            Assert.InRange(Level(audio) / free, low, high);
            Assert.Equal(1f, audio.System.OcclusionOf(voice));
            audio.System.Walls = Walls.Ahead(-100f);
            Assert.Equal(1f, Level(audio) / free, 0.001f);
            Assert.Equal(0f, audio.System.OcclusionOf(voice));
        }
    }

    /// <summary>Walls that hide nothing leave the mix as it was, bit for bit.</summary>
    [MiniaudioFact]
    public void AFreeSoundIsUntouched()
    {
        Assert.Equal(Mixed(null), Mixed(Walls.Ahead(-100f)));

        static float[] Mixed(Walls? walls)
        {
            using var audio = new OfflineAudio(("hum", Hum));
            audio.System.SetMix(Mix);
            audio.System.Walls = walls;
            audio.Run(0.1f);
            audio.System.Play("hum", 0, 0, new VoicePlacement(new Vector3(1f, 0f, -4f)));
            return audio.Run(0.5f);
        }
    }

    [Fact]
    public void PassingACornerIsGradual()
    {
        var sound = new Vector3(0f, 0f, -4f);
        var steps = new[] { -1f, -0.2f, 0.2f, 1f }.Select(edge => Occluder.Blocked(Walls.Ahead(edge), Vector3.Zero, sound, out _)).ToArray();
        Assert.Equal(0f, steps[0]);
        Assert.InRange(steps[1], 0.1f, 0.4f);
        Assert.InRange(steps[2], 0.6f, 0.9f);
        Assert.Equal(1f, steps[3]);

        // A foot on the ground: what is below the ground does not count, and the ground does not hide it.
        var ground = new Walls((origin, way) => way.Y < 0f && origin.Y > 0f ? origin.Y / -way.Y : null);
        Assert.Equal(0f, Occluder.Blocked(ground, new Vector3(0f, 1.7f, 0f), new Vector3(0f, 0f, -5f), out var rays));
        Assert.InRange(rays, 1, 9);
    }

    [MiniaudioFact]
    public void TheRainFollowsItsStrengthAndTheRoof()
    {
        using var audio = new OfflineAudio(("open", Hiss), ("roof", OfflineAudio.Sound("gen:sine 300 1", "loop = 1", "attenuation = none", "bus = ambient")));
        audio.System.SetMix(AudioMix.Default with { Rain = new RainMix("open", "roof", 0.5f, 0.2f) });
        Assert.Equal(0f, Level(audio));
        audio.System.Rain = 1f;
        var full = audio.Run(0.6f);
        var level = OfflineAudio.Rms(full, 0, 0.3f, 0.6f);
        Assert.Equal(6000f, OfflineAudio.Pitch(full, 0.3f, 0.6f), 20f);
        audio.System.Rain = 0.25f;
        Assert.Equal(0.5f, Level(audio) / level, 0.02f);

        audio.System.Walls = Walls.Roof(3f);
        audio.Run(0.6f);
        Assert.Equal(0f, audio.System.SkyOpenness);
        Assert.Equal(300f, OfflineAudio.Pitch(audio.Run(0.6f), 0.3f, 0.6f), 2f);
        // The region knows better than the rays, and a deep room hears none.
        audio.System.SetScene(Region(RegionSound.Default with { Sky = SkyMode.Open }), null);
        audio.Run(0.6f);
        Assert.Equal(1f, audio.System.SkyOpenness);
        audio.System.SetScene(Region(RegionSound.Default with { Rain = 0f }), null);
        Assert.Equal(0f, Level(audio));
        audio.System.SetScene(AudioScene.Empty, null);
        audio.System.Rain = 0.005f;
        Assert.Equal(0f, Level(audio));
        Assert.Equal(0, audio.System.ActiveVoices);
    }

    [MiniaudioFact]
    public void ASourceCanFollowTheRain()
    {
        using var audio = new OfflineAudio(("hum", Hum));
        audio.System.SetScene(new AudioScene([], [], [new SoundSource("eave", "hum", new Vector3(0f, 0f, -1f)) { FollowsRain = true }]), null);
        Assert.Equal(0f, Level(audio));
        audio.System.Rain = 1f;
        var full = Level(audio);
        Assert.True(full > 0.1f);
        audio.System.Rain = 0.5f;
        Assert.Equal(0.5f, Level(audio) / full, 0.01f);
    }

    /// <summary>Two layers of the same tone, one always there: in step they add up to exactly twice the wave, also when the second is heard much later.</summary>
    [MiniaudioFact]
    public void TheLayersOfATrackRunInStep()
    {
        foreach (var file in (string[])["gen:sine 480 1", "tone.wav"])
        {
            using var audio = new OfflineAudio();
            WriteTone(Path.Combine(audio.Folder, "tone.wav"));
            using var system = WithMusic(audio, [("a", Loop(file)), ("b", Loop(file))], ("ruin", "fade_in_seconds = 0.1\nfade_out_seconds = 0.2\nlayer.bed.sound = a\nlayer.bed.situation = always\nlayer.pulse.sound = b\nlayer.pulse.situation = test.danger\nlayer.pulse.from = 0.2\nlayer.pulse.full = 0.6\n"));
            system.SetMix(AudioMix.Default with { Track = "ruin" });
            var one = Level(audio, system);
            Assert.True(one > 0.1f, audio.Log.ToString());
            Assert.True(system.HasSituation(Situation));
            // Past the end of the loop by now.
            Run(audio, system, 1.3f);
            system.SetSituation(Situation, 1f);
            Assert.Equal(2f, Level(audio, system) / one, 0.001f);
            system.SetSituation(Situation, 0.4f);
            Assert.Equal(1.5f, Level(audio, system) / one, 0.001f);
            Assert.Equal(2, system.Started);
            Assert.Equal(0, system.ActiveVoices);
        }
    }

    [MiniaudioFact]
    public void RegionsChangeTheTrackAndTheSameOneGoesOn()
    {
        using var audio = new OfflineAudio();
        const string Bed = "fade_in_seconds = 0.1\nfade_out_seconds = 0.1\nlayer.bed.situation = always\nlayer.bed.sound = ";
        using var system = WithMusic(audio, [("low", Loop("gen:sine 240 1")), ("high", Loop("gen:sine 960 1"))], ("yard", Bed + "low\n"), ("shed", Bed + "high\n"));
        system.SetScene(Region(RegionSound.Default with { Music = "yard" }), null);
        Assert.Equal(240f, OfflineAudio.Pitch(Run(audio, system, 0.6f), 0.3f, 0.6f), 1f);
        system.SetMix(AudioMix.Default with { Track = "yard" });
        system.SetScene(Region(RegionSound.Default), null);
        Assert.Equal(240f, OfflineAudio.Pitch(Run(audio, system, 0.6f), 0.3f, 0.6f), 1f);
        Assert.Equal(1, system.Started);
        system.SetScene(Region(RegionSound.Default with { Music = "shed" }), null);
        Assert.Equal(960f, OfflineAudio.Pitch(Run(audio, system, 0.6f), 0.3f, 0.6f), 1f);
        Assert.Equal("shed", system.Track);
        system.SetScene(Region(RegionSound.Default with { Music = MusicTrack.None }), null);
        Assert.Equal(0f, Level(audio, system));
        system.SetScene(Region(RegionSound.Default with { Music = "" }), null);
        Assert.Equal(0f, Level(audio, system));
        system.SetScene(Region(RegionSound.Default with { Music = "attic" }), null);
        Run(audio, system, 0.1f);
        Assert.Contains("'attic': there is no such track", audio.Log.ToString());
    }

    /// <summary>A layer whose sound is deleted while the game runs silences the track, instead of starting it over every frame.</summary>
    [MiniaudioFact]
    public void ATrackThatLostALayerIsSilent()
    {
        using var audio = new OfflineAudio();
        using var system = WithMusic(audio, [("low", Loop("gen:sine 240 1")), ("high", Loop("gen:sine 960 1"))], ("t", "fade_in_seconds = 0.1\nfade_out_seconds = 0.1\nlayer.a.sound = low\nlayer.a.situation = always\nlayer.b.sound = high\nlayer.b.situation = always\n"));
        system.SetMix(AudioMix.Default with { Track = "t" });
        Assert.True(Level(audio, system) > 0.1f);
        File.Delete(Path.Combine(audio.Folder, "high.sound"));
        system.ReloadSounds();
        Assert.Equal(0f, Level(audio, system));
    }

    [Fact]
    public void ALayerCanGiveWay()
    {
        var layer = new MusicLayer("calm", "a", Situation, 0.6f, 0.2f);
        Assert.Equal([1f, 1f, 0.5f, 0f, 0f], new[] { 0f, 0.2f, 0.4f, 0.6f, 1f }.Select(level => MathF.Round(layer.VolumeAt(level), 4)));
    }

    [Fact]
    public void MusicTextsReadStrictly()
    {
        const string Good = "fade_in_seconds = 2\nfade_out_seconds = 8\nlayer.a.sound = x\nlayer.a.situation = test.danger\nlayer.a.from = 0.1\nlayer.a.full = 0.5\n";
        Assert.Equal(new MusicLayer("a", "x", Situation, 0.1f, 0.5f), Assert.Single(MusicTrack.Parse("t.music", Good).Layers));
        Fails(Good.Replace("0.5", "0.1"), "t.music:6: 'layer.a.full' must differ");
        Fails(Good.Replace("test.danger", "always"), "t.music:5: 'layer.a.from' is not a known key here");
        Fails(Good.Replace("layer.a.from = 0.1\n", ""), "t.music: missing key 'layer.a.from'");
        Fails("fade_in_seconds = 2\nfade_out_seconds = 8\n", "t.music: a track has 1 to 8 layers");

        static void Fails(string text, string message) => Assert.StartsWith(message, Assert.Throws<FormatException>(() => MusicTrack.Parse("t.music", text)).Message);
    }

    [MiniaudioFact]
    public void LayersThatCannotRunTogetherAreRefused()
    {
        using var audio = new OfflineAudio();
        const string Track = "fade_in_seconds = 1\nfade_out_seconds = 1\nlayer.a.sound = one\nlayer.a.situation = always\nlayer.b.sound = two\nlayer.b.situation = always\n";
        foreach (var (two, problem) in new[] { (Loop("gen:sine 480 2"), "frames long"), (Loop("gen:sine 480 1", "pitch_max = 1.1"), "pitch_min = pitch_max = 1"), (Loop("gen:sine 480 1", "bus = effects"), "bus = music") })
        {
            using var system = WithMusic(audio, [("one", Loop("gen:sine 480 1")), ("two", two)], ("t", Track));
            Assert.Contains(problem, audio.Log.ToString());
            Assert.False(system.HasSituation(Situation));
        }
        WriteTone(Path.Combine(audio.Folder, "tone.mp3"));
        File.WriteAllText(Path.Combine(audio.Folder, "mp3.sound"), Loop("tone.mp3"));
        audio.Bank.Poll();
        Assert.Contains("music has to be flac or wav", audio.Log.ToString());
    }

    [Fact]
    public void TheMixReadsItsGroupsWholeOrNotAtAll()
    {
        const string Volumes = "audio.volume.master = 1\naudio.volume.music = 1\naudio.volume.ambient = 1\naudio.volume.effects = 1\naudio.volume.interface = 1\n";
        var plain = AudioMix.Parse("m", Volumes);
        Assert.True(plain.Rain == null && plain.Occlusion == null && plain.Track.Length == 0);
        var all = AudioMix.Parse("m", Volumes + "audio.music = ruin\naudio.occlusion.cutoff = 900\naudio.occlusion.volume = 0.45\naudio.occlusion.fade_seconds = 0.15\naudio.rain.open = a\naudio.rain.roof = b\naudio.rain.curve = 0.6\naudio.rain.fade_seconds = 1.5\n");
        Assert.Equal((new OcclusionSettings(900f, 0.45f, 0.15f), new RainMix("a", "b", 0.6f, 1.5f), "ruin"), (all.Occlusion, all.Rain, all.Track));
        Assert.StartsWith("m: missing key 'audio.rain.roof'", Assert.Throws<FormatException>(() => AudioMix.Parse("m", Volumes + "audio.rain.open = a\n")).Message);
    }

    [Fact]
    public void ARegionSpeaksOnceTheListenerIsWellInside()
    {
        var registry = TestScenes.Registry;
        var scene = ComposedScene.Compose(
        [
            SceneFile.Parse("entity.yard.region.size = 10 10 10\nentity.yard.region_sound.music = calm\nentity.beast.creature.plan = x.params\nentity.beast.sound_source.sound = hum.sound\n", "yard.scene", registry),
            SceneFile.Parse("entity.shed.transform.position = 10 0 0\nentity.shed.region.size = 10 10 10\nentity.shed.region_sound.sky = roof\nentity.shed.region_sound.rain = 0.5\n", "shed.scene", registry),
            SceneFile.Parse("entity.attic.transform.position = 30 0 0\nentity.attic.region.size = 10 10 10\nentity.attic.region_sound.music = none\n", "attic.scene", registry),
        ], PrefabLibrary.Scan(registry));
        var regions = new RegionAudio(scene);
        Assert.Equal(new RegionSound("calm", 1f, SkyMode.Auto), At(0f));
        Assert.True(regions.Heard.Sources[0] is { Moves: true, IsOnCreature: true });
        Assert.Equal("calm", At(5.5f).Music);
        Assert.Equal(new RegionSound(MusicTrack.Default, 0.5f, SkyMode.Roof), At(6.5f));
        Assert.Equal(SkyMode.Roof, At(4.5f).Sky);
        Assert.Equal("calm", At(3.5f).Music);
        Assert.Equal("calm", At(-6f).Music);
        Assert.Equal(RegionSound.Default, At(-8f));
        // In a scene "none" reads as the empty text: no music, not the mix's.
        Assert.Equal("", At(30f).Music);
        // Its creature goes about: it is heard from wherever it is.
        At(200f);
        Assert.Equal("beast", Assert.Single(regions.Heard.Sources).Name);

        RegionSound At(float x)
        {
            regions.Update(new Vector3(x, 0f, 0f));
            return regions.Heard.Region;
        }
    }

    [MiniaudioFact]
    public void AllOfItAllocatesNothingOnceItRuns()
    {
        using var audio = new OfflineAudio();
        var walls = Walls.Ahead(0f);
        using var system = WithMusic(audio, [("hum", Hum.Replace("max_instances = 8", "max_instances = 64")), ("hiss", Hiss), ("a", Loop("gen:sine 480 1"))], ("t", "fade_in_seconds = 9\nfade_out_seconds = 9\nlayer.a.sound = a\nlayer.a.situation = test.danger\nlayer.a.from = 0\nlayer.a.full = 1\n"));
        system.SetMix(Mix with { Rain = new RainMix("hiss", "hiss", 0.5f, 1f), Track = "t" });
        system.SetScene(new AudioScene([], [], [.. Enumerable.Range(0, 20).Select(i => new SoundSource($"s{i}", "hum", new Vector3(i % 5, 0f, -4f)) { Moves = i % 2 == 0 })]), null);
        system.Walls = walls;
        var step = 0;
        for (var i = 0; i < 30; i++)
            Frame();
        var (before, from) = (walls.Rays, step);
        Assert.Equal(0.0, ManagedAllocation.PerFrame(120, _ => Frame()));
        // The budget, what the last voice goes over it, one source that starts, and the sky.
        Assert.InRange((walls.Rays - before) / (step - from), 2, 96 + 9 + 9 + 2);

        void Frame()
        {
            step++;
            system.Rain = 0.5f + 0.4f * MathF.Sin(step * 0.1f);
            system.SetSituation(Situation, 0.5f + 0.4f * MathF.Sin(step * 0.03f));
            system.ChangeSource("s2", new SourceState(step / 10 % 2 == 0, 0.5f, new Vector3(step % 7, 0f, -4f), default, false));
            system.Update(new Vector3(MathF.Sin(step * 0.05f), 0f, 0f), -Vector3.UnitZ, Vector3.UnitY, OfflineAudio.Step);
        }
    }

    private static AudioScene Region(RegionSound region) => new([], [], []) { Region = region };

    private static string Loop(string file, params string[] changes) => OfflineAudio.Sound(file, ["loop = 1", "attenuation = none", .. changes.Any(change => change.StartsWith("bus", StringComparison.Ordinal)) ? changes : [.. changes, "bus = music"]]);

    private static float Level(OfflineAudio audio) => OfflineAudio.Rms(audio.Run(0.8f), 0, 0.5f, 0.8f);

    private static float Level(OfflineAudio audio, AudioSystem system) => OfflineAudio.Rms(Run(audio, system, 0.8f), 0, 0.5f, 0.8f);

    private static float[] Run(OfflineAudio audio, AudioSystem system, float seconds)
    {
        var block = new float[MiniaudioBackend.SampleRate / 60 * 2];
        var mix = new List<float>();
        for (var i = 0; i < (int)MathF.Round(seconds * 60f); i++)
        {
            system.Update(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, OfflineAudio.Step);
            audio.Backend.Render(block);
            mix.AddRange(block);
        }
        return [.. mix];
    }

    // A second system on the backend of the rig, with a bank of music.
    private static AudioSystem WithMusic(OfflineAudio audio, (string Name, string Text)[] sounds, params (string Name, string Text)[] tracks)
    {
        foreach (var (name, text) in sounds)
        {
            var path = Path.Combine(audio.Folder, name + ".sound");
            File.WriteAllText(path, text);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(audio.Bank.Count + Random.Shared.Next(1000)));
        }
        audio.Bank.Poll();
        foreach (var (name, text) in tracks)
            File.WriteAllText(Path.Combine(audio.Folder, name + ".music"), text);
        return new AudioSystem(audio.Backend, audio.Bank, audio.Log, music: new MusicBank(audio.Folder, audio.Bank, audio.Log));
    }

    // One second of the 480 Hz tone as 16 bit mono.
    private static void WriteTone(string path)
    {
        const int Rate = MiniaudioBackend.SampleRate;
        using var file = new BinaryWriter(File.Create(path));
        file.Write(Encoding.ASCII.GetBytes("RIFF"));
        file.Write(36 + Rate * 2);
        file.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        file.Write(16);
        file.Write((short)1);
        file.Write((short)1);
        file.Write(Rate);
        file.Write(Rate * 2);
        file.Write((short)2);
        file.Write((short)16);
        file.Write(Encoding.ASCII.GetBytes("data"));
        file.Write(Rate * 2);
        for (var i = 0; i < Rate; i++)
            file.Write((short)(16000 * Math.Sin(2 * Math.PI * 480 * i / Rate)));
    }
}
